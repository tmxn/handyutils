using System.Diagnostics;
using System.Net.Http;

namespace DisplacerLlama;

public enum LlamaState { Idle, Starting, Running, Displaced, Error, Paused, Suspended }

/// <summary>
/// Owns the llama-server child process: starts it from llama.txt, kills it
/// instantly when a game appears, relaunches it once the coast is clear.
/// Kill is always TerminateProcess (Process.Kill, whole tree): graceful
/// shutdown would keep the CUDA context alive for seconds — the whole point
/// of displacing is freeing the 6 GB before the game allocates.
/// </summary>
public sealed class LlamaSupervisor : IDisposable
{
    private readonly DisplacerConfig _cfg;
    private readonly AppLog _log;
    private readonly GameDetector _detector;
    private readonly object _lock = new();
    private Process? _process;
    private DateTime? _gameClearSince;
    private DateTime? _startReadyAt; // non-null while waiting for startup_delay_seconds
    private DateTime _nextRetry = DateTime.MinValue;
    private CancellationTokenSource? _healthCts;
    private bool _disposed, _paused;
    private bool _suspended, _shuttingDown; // power events: never relaunch while suspended/shutting down
    private bool _intentionalKill; // set by KillServer so Exited doesn't schedule a spurious retry

    public event Action<LlamaState>? StateChanged;
    public LlamaState State { get; private set; } = LlamaState.Idle;
    public int? LlamaPid { get { lock (_lock) return _process is { HasExited: false } ? _process.Id : null; } }

    public LlamaSupervisor(DisplacerConfig cfg, AppLog log, GameDetector detector)
    {
        _cfg = cfg; _log = log; _detector = detector;
        _detector.GameDetected += OnGameDetected;
        _detector.GameProcessExited += _ => CheckClearTimer();
    }

    private void SetState(LlamaState s)
    {
        if (State == s) return;
        State = s;
        _log.Info($"State: {State}");
        StateChanged?.Invoke(s);
    }

    /// <summary>Suspend/hibernate imminent: kill llama-server NOW, before Windows
    /// preserves the GPU context into hiberfil.sys / hybrid-sleep RAM dump.
    /// Tick() will not relaunch until a resume event clears _suspended.</summary>
    public void OnSuspending(string reason)
    {
        if (_shuttingDown) return;
        if (_suspended) return; // duplicate report from a second power source
        _suspended = true;
        _gameClearSince = null;
        if (_cfg.KillOnSuspend)
        {
            _log.Warn($"Suspending ({reason}) - killing llama-server before GPU state is preserved.");
            KillServer($"suspending ({reason})");
        }
        else _log.Warn($"Suspending ({reason}) - kill_on_suspend=false, llama-server left running.");
        SetState(LlamaState.Suspended);
    }

    /// <summary>Resume from suspend/hibernate: kill any surviving process,
    /// because its CUDA context/VRAM did not survive even if /health still
    /// answers. Then schedule a fresh launch after the startup delay.</summary>
    public void OnResuming(string reason)
    {
        // Duplicate power sources can report the same resume twice. Do not
        // restart the delay a second time while a launch is already pending.
        lock (_lock)
        {
            if (!_suspended && _process == null && _startReadyAt != null) return;
        }
        _suspended = false;
        _log.Info($"Resumed ({reason}) - replacing any stale llama-server process.");
        if (State is LlamaState.Running or LlamaState.Starting)
            KillServer($"resume ({reason}) - fresh GPU context required");
        _gameClearSince = null;
        _nextRetry = DateTime.MinValue;
        if (_paused) { SetState(LlamaState.Paused); return; }
        SetState(LlamaState.Idle);
        RequestStart();
    }

    /// <summary>Shutdown/logoff: kill llama-server, never relaunch.</summary>
    public void OnShuttingDown(string reason)
    {
        if (_shuttingDown) return;
        _shuttingDown = true;
        _suspended = false;
        if (_cfg.KillOnShutdown)
        {
            _log.Warn($"Shutting down ({reason}) - killing llama-server.");
            KillServer($"shutting down ({reason})");
        }
        else _log.Warn($"Shutting down ({reason}) - kill_on_shutdown=false, llama-server left running.");
    }

    public void Start()
    {
        if (_suspended || _shuttingDown) return;
        if (!_cfg.AutostartLlama) { _log.Info("autostart_llama=false; llama-server will not be started automatically."); return; }
        if (!_detector.WmiAvailable)
        {
            // Fail-safe: blind detection must never start the model.
            _log.Error("Refusing to start llama-server: WMI StartTrace is not available.");
            SetState(LlamaState.Error);
            _nextRetry = DateTime.MinValue;
            return;
        }
        if (_detector.ActiveGameCount > 0)
        {
            SetState(LlamaState.Displaced);
            _log.Info("A game is already running; waiting for it to exit before starting llama-server.");
            return;
        }
        RequestStart();
    }

    public void Pause(bool pause)
    {
        _paused = pause;
        if (pause) { _log.Warn("Paused by user: displacement and relaunch suspended."); SetState(LlamaState.Paused); }
        else { _log.Info("Resumed by user."); SetState(LlamaState.Idle); CheckClearTimer(); if (!_suspended && !_shuttingDown) RequestStart(); }
    }

    public void RestartNow()
    {
        _log.Info("Manual restart requested.");
        KillServer("manual restart");
        _nextRetry = DateTime.MinValue;
        RequestStart();
    }

    public void ForceKill() => KillServer("manual force-kill");

    /// <summary>1 Hz watchdog: relaunch when game-free for relaunch_delay,
    /// finish the one-time startup delay, and retry after errors.</summary>
    public void Tick()
    {
        if (_disposed || _paused || _suspended || _shuttingDown) return;

        if (State == LlamaState.Starting)
        {
            DateTime? ready;
            Process? current;
            lock (_lock)
            {
                ready = _startReadyAt;
                if (_process is { HasExited: true }) _process = null;
                current = _process;
            }
            if (current == null && ready != null)
            {
                if (DateTime.UtcNow < ready.Value) return;
                _startReadyAt = null;
                TryStart();
                return;
            }
        }

        if (State is LlamaState.Running or LlamaState.Starting)
        {
            lock (_lock) { if (_process is { HasExited: true }) _process = null; }
            if (_process == null && !_intentionalKill && _startReadyAt == null)
            {
                if (State == LlamaState.Running)
                    _log.Warn("llama-server exited unexpectedly; will retry.");
                SetState(LlamaState.Error);
                _nextRetry = DateTime.UtcNow.AddSeconds(5);
            }
            return;
        }
        if (State == LlamaState.Displaced)
        {
            if (_detector.ActiveGameCount == 0)
            {
                _gameClearSince ??= DateTime.UtcNow;
                if ((DateTime.UtcNow - _gameClearSince.Value).TotalSeconds >= _cfg.RelaunchDelaySeconds)
                {
                    _gameClearSince = null;
                    RequestStart();
                }
            }
            else _gameClearSince = null;
            return;
        }
        if (State is LlamaState.Error or LlamaState.Idle)
        {
            if (_detector.ActiveGameCount > 0) { SetState(LlamaState.Displaced); return; }
            if (DateTime.UtcNow >= _nextRetry) { _nextRetry = DateTime.UtcNow.AddSeconds(10); RequestStart(); }
        }
    }

    /// <summary>Schedule a launch, waiting once for the NVIDIA driver/GPU to
    /// initialize. The pending launch is cancelled by game, suspend, pause,
    /// shutdown, or another kill.</summary>
    private void RequestStart()
    {
        if (_disposed || _paused || _suspended || _shuttingDown || !_detector.WmiAvailable) return;
        if (_detector.ActiveGameCount > 0) { SetState(LlamaState.Displaced); return; }
        lock (_lock) { if (_process != null) return; }
        if (_cfg.StartupDelaySeconds > 0)
        {
            _startReadyAt = DateTime.UtcNow.AddSeconds(_cfg.StartupDelaySeconds);
            SetState(LlamaState.Starting);
            _log.Info($"Startup delay: {_cfg.StartupDelaySeconds:0.##} s before launching llama-server (GPU initialization).");
            return;
        }
        _startReadyAt = null;
        TryStart();
    }

    private void CheckClearTimer()
    {
        // A game process exited; if none remain, start the relaunch countdown.
        if (State == LlamaState.Displaced && _detector.ActiveGameCount == 0)
            _gameClearSince ??= DateTime.UtcNow;
    }

    private void OnGameDetected(GameHit hit)
    {
        if (_paused) { _log.Warn($"Game detected but displacer is paused: {hit.ProcessName} — llama-server left running."); return; }
        _gameClearSince = null;
        if (State is LlamaState.Running or LlamaState.Starting)
            KillServer($"game detected: {hit.ProcessName} ({hit.Reason})");
        SetState(LlamaState.Displaced);
    }

    private void TryStart()
    {
        if (_disposed || _paused || _suspended || _shuttingDown || !_detector.WmiAvailable) return;
        if (_detector.ActiveGameCount > 0) { SetState(LlamaState.Displaced); return; }
        LlamaCommand cmd;
        try { cmd = LlamaCommandParser.Load(_cfg.LlamaConfigFile); }
        catch (Exception ex)
        {
            _log.Error($"Cannot read {_cfg.LlamaConfigFile}: {ex.Message}. Fix the file; retrying in 10 s.");
            SetState(LlamaState.Error); _nextRetry = DateTime.UtcNow.AddSeconds(10);
            return;
        }
        if (!File.Exists(cmd.ExePath))
        {
            _log.Error($"llama-server executable not found: {cmd.ExePath}. Retry in 10 s.");
            SetState(LlamaState.Error); _nextRetry = DateTime.UtcNow.AddSeconds(10);
            return;
        }
        _log.Info($"Starting llama-server: \"{cmd.ExePath}\" {string.Join(' ', cmd.Args.Select(Quote))}");
        var psi = new ProcessStartInfo
        {
            FileName = cmd.ExePath,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
            WorkingDirectory = Path.GetDirectoryName(cmd.ExePath) ?? _cfg.BaseDir,
        };
        foreach (var a in cmd.Args) psi.ArgumentList.Add(a);

        Process proc;
        try { proc = Process.Start(psi) ?? throw new InvalidOperationException("Process.Start returned null"); }
        catch (Exception ex)
        {
            _log.Error($"Failed to start llama-server: {ex.Message}. Retry in 10 s.");
            SetState(LlamaState.Error); _nextRetry = DateTime.UtcNow.AddSeconds(10);
            return;
        }
        _intentionalKill = false;
        lock (_lock) _process = proc;
        proc.OutputDataReceived += (_, e) =>
        {
            if (e.Data == null) return;
            if (_cfg.LogLlamaOutput || _cfg.Verbose) _log.Info($"[llama stdout] {e.Data}");
        };
        proc.ErrorDataReceived += (_, e) =>
        {
            if (e.Data == null) return;
            if (_cfg.LogLlamaOutput || _cfg.Verbose) _log.Warn($"[llama stderr] {e.Data}");
        };
        proc.EnableRaisingEvents = true;
        proc.Exited += (_, _) =>
        {
            int? code = null;
            try { code = proc.ExitCode; } catch { }
            _log.Warn($"llama-server exited (code {code})" + (State is LlamaState.Displaced or LlamaState.Paused ? " — displacement, expected." : "."));
            lock (_lock) { if (ReferenceEquals(_process, proc)) _process = null; }
            if (!_intentionalKill && State is LlamaState.Running or LlamaState.Starting)
            {
                SetState(LlamaState.Error);
                _nextRetry = DateTime.UtcNow.AddSeconds(5);
            }
        };
        proc.BeginOutputReadLine();
        proc.BeginErrorReadLine();
        SetState(LlamaState.Starting);
        _ = WatchHealthAsync(cmd.Port);
    }

    private async Task WatchHealthAsync(int port)
    {
        _healthCts?.Cancel();
        _healthCts = new CancellationTokenSource();
        var token = _healthCts.Token;
        var deadline = DateTime.UtcNow.AddSeconds(_cfg.HealthTimeoutSeconds);
        using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(3) };
        while (DateTime.UtcNow < deadline && !token.IsCancellationRequested)
        {
            try
            {
                lock (_lock) { if (_process is not { HasExited: false }) return; }
                var resp = await http.GetAsync($"http://127.0.0.1:{port}/health", token);
                if (resp.IsSuccessStatusCode)
                {
                    _log.Info($"llama-server HTTP healthy on port {port} (HTTP only; GPU/model state is not checked).");
                    if (State == LlamaState.Starting) SetState(LlamaState.Running);
                    return;
                }
            }
            catch (HttpRequestException) { /* not up yet */ }
            catch (OperationCanceledException) { return; }
            catch { }
            try { await Task.Delay(2000, token); } catch (OperationCanceledException) { return; }
        }
        if (State == LlamaState.Starting)
            _log.Warn($"llama-server did not answer /health on port {port} within {_cfg.HealthTimeoutSeconds} s (still marked Starting; process left alone).");
    }

    public void KillServer(string reason)
    {
        _intentionalKill = true;
        _startReadyAt = null; // cancel a pending delayed launch too
        Process? proc;
        lock (_lock) { proc = _process; _process = null; }
        if (proc == null) return;
        _healthCts?.Cancel();
        if (proc.HasExited) { _log.Info($"llama-server already exited (code {SafeExitCode(proc)}) — {reason}."); return; }
        _log.Warn($"Killing llama-server (PID {proc.Id}) — {reason}.");
        try { proc.Kill(entireProcessTree: true); }
        catch (Exception ex) { _log.Error($"Process.Kill failed: {ex.Message}"); return; }
        if (proc.WaitForExit(TimeSpan.FromSeconds(_cfg.KillTimeoutSeconds)))
            _log.Info($"llama-server terminated (code {SafeExitCode(proc)}) - VRAM should be free now.");
        else
            _log.Error($"llama-server (PID {proc.Id}) did not exit within {_cfg.KillTimeoutSeconds} s after Kill().");
    }

    private static int? SafeExitCode(Process p) { try { return p.ExitCode; } catch { return null; } }
    private static string Quote(string a) => a.Contains(' ') ? $"\"{a}\"" : a;

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _healthCts?.Cancel();
        KillServer("shutting down");
    }
}
