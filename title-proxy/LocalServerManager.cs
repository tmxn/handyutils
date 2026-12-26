using System.Diagnostics;

namespace TitleProxy;

/// <summary>
/// Owns only the local CPU llama-server process that this proxy starts.
/// An already-running local server is used but never killed by this class.
/// </summary>
public sealed class LocalServerManager : IAsyncDisposable
{
    private readonly TitleProxyConfig _config;
    private readonly AppLog _log;
    private readonly HttpClient _http = new() { Timeout = Timeout.InfiniteTimeSpan };
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly CancellationTokenSource _stop = new();
    private readonly PeriodicTimer _idleTimer = new(TimeSpan.FromSeconds(1));

    private Process? _ownedProcess;
    private int _activeLocalRequests;
    private DateTimeOffset _lastActivity = DateTimeOffset.UtcNow;
    private Task? _idleTask;
    private bool _disposed;

    public LocalServerManager(TitleProxyConfig config, AppLog log)
    {
        _config = config;
        _log = log;
    }

    public void Start() => _idleTask = Task.Run(() => IdleLoopAsync(_stop.Token));

    public async Task BeginRequestAsync(CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            await EnsureRunningLockedAsync(cancellationToken);
            _activeLocalRequests++;
            _lastActivity = DateTimeOffset.UtcNow;
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task EndRequestAsync()
    {
        await _gate.WaitAsync();
        try
        {
            if (_activeLocalRequests > 0) _activeLocalRequests--;
            _lastActivity = DateTimeOffset.UtcNow;
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task EnsureRunningLockedAsync(CancellationToken cancellationToken)
    {
        if (await IsHealthyAsync(cancellationToken))
        {
            if (_ownedProcess is not null && _ownedProcess.HasExited)
            {
                _ownedProcess.Dispose();
                _ownedProcess = null;
            }
            _lastActivity = DateTimeOffset.UtcNow;
            return;
        }

        if (_ownedProcess is not null && !_ownedProcess.HasExited)
        {
            try
            {
                await WaitForHealthyLockedAsync(_ownedProcess, cancellationToken);
                return;
            }
            catch
            {
                KillOwnedLocked();
                throw;
            }
        }

        if (_ownedProcess is not null)
        {
            _ownedProcess.Dispose();
            _ownedProcess = null;
        }

        if (!File.Exists(_config.CpuServerExe))
            throw new InvalidOperationException($"CPU llama-server executable not found: {_config.CpuServerExe}");
        if (!File.Exists(_config.CpuModelPath))
            throw new InvalidOperationException($"CPU title model not found: {_config.CpuModelPath}");

        var startInfo = new ProcessStartInfo
        {
            FileName = _config.CpuServerExe,
            WorkingDirectory = Path.GetDirectoryName(_config.CpuServerExe) ?? string.Empty,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
        };
        foreach (var argument in _config.CpuArguments()) startInfo.ArgumentList.Add(argument);

        // These are child-process settings only; they do not affect either remote server.
        startInfo.Environment["CUDA_VISIBLE_DEVICES"] = "-1";
        startInfo.Environment["HIP_VISIBLE_DEVICES"] = "-1";
        startInfo.Environment["GGML_VK_VISIBLE_DEVICES"] = "-1";

        var process = new Process { StartInfo = startInfo };
        try
        {
            if (!process.Start()) throw new InvalidOperationException("Could not start the CPU llama-server process.");
            _ownedProcess = process;
            _lastActivity = DateTimeOffset.UtcNow;
            _log.Info($"Launched owned CPU title server PID {process.Id} at {_config.LocalBaseUrl}.");
            _ = PumpOutputAsync(process, process.StandardOutput, "stdout");
            _ = PumpOutputAsync(process, process.StandardError, "stderr");
            await WaitForHealthyLockedAsync(process, cancellationToken);
        }
        catch
        {
            if (ReferenceEquals(_ownedProcess, process)) KillOwnedLocked();
            else process.Dispose();
            throw;
        }
    }

    private async Task WaitForHealthyLockedAsync(Process process, CancellationToken cancellationToken)
    {
        var deadline = DateTimeOffset.UtcNow.AddSeconds(_config.CpuStartupTimeoutSeconds);
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (process.HasExited)
                throw new InvalidOperationException($"CPU llama-server exited during startup (code {process.ExitCode}).");
            if (await IsHealthyAsync(cancellationToken)) return;
            if (DateTimeOffset.UtcNow >= deadline)
                throw new TimeoutException($"CPU title server did not become healthy within {_config.CpuStartupTimeoutSeconds} seconds.");
            await Task.Delay(250, cancellationToken);
        }
    }

    private async Task<bool> IsHealthyAsync(CancellationToken cancellationToken)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromMilliseconds(_config.HealthTimeoutMilliseconds));
        try
        {
            using var response = await _http.GetAsync(_config.LocalBaseUrl + "/health", timeout.Token);
            return response.IsSuccessStatusCode;
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested) { return false; }
        catch (HttpRequestException) { return false; }
    }

    private async Task IdleLoopAsync(CancellationToken cancellationToken)
    {
        try
        {
            while (await _idleTimer.WaitForNextTickAsync(cancellationToken))
            {
                await _gate.WaitAsync(cancellationToken);
                try
                {
                    if (_ownedProcess is null) continue;
                    if (_ownedProcess.HasExited)
                    {
                        _ownedProcess.Dispose();
                        _ownedProcess = null;
                        continue;
                    }

                    var idleFor = DateTimeOffset.UtcNow - _lastActivity;
                    if (_activeLocalRequests == 0 &&
                        idleFor >= TimeSpan.FromSeconds(_config.CpuIdleSeconds))
                    {
                        _log.Info($"CPU title server idle for {idleFor.TotalSeconds:F0}s; stopping owned PID {_ownedProcess.Id}.");
                        KillOwnedLocked();
                    }
                }
                finally
                {
                    _gate.Release();
                }
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { }
    }

    private void KillOwnedLocked()
    {
        var process = _ownedProcess;
        if (process is null) return;
        _ownedProcess = null;
        try
        {
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
                if (!process.WaitForExit(5000))
                    _log.Error($"CPU title server PID {process.Id} did not exit within five seconds.");
            }
        }
        catch (Exception ex)
        {
            _log.Error($"Could not stop CPU title server: {ex.Message}");
        }
        finally
        {
            process.Dispose();
        }
    }

    private async Task PumpOutputAsync(Process process, StreamReader reader, string streamName)
    {
        try
        {
            while (await reader.ReadLineAsync() is { } line)
                _log.Info($"cpu {streamName}: {line}");
        }
        catch (Exception ex)
        {
            try
            {
                if (!process.HasExited) _log.Error($"cpu {streamName} reader: {ex.Message}");
            }
            catch { /* process already disposed during shutdown */ }
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed) return;
        _disposed = true;
        _stop.Cancel();
        if (_idleTask is not null)
        {
            try { await _idleTask; }
            catch (Exception ex) { _log.Error($"Idle loop stopped with error: {ex.Message}"); }
        }

        await _gate.WaitAsync();
        try { KillOwnedLocked(); }
        finally { _gate.Release(); }

        _idleTimer.Dispose();
        _stop.Dispose();
        _gate.Dispose();
        _http.Dispose();
    }
}
