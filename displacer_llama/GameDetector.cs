using System.Diagnostics;
using System.Management;

namespace DisplacerLlama;

/// <summary>A process classified as a game.</summary>
public sealed record GameHit(int Pid, string ProcessName, string? ExePath, string Source, string Reason);

/// <summary>
/// WMI-only game detection. No process-list scans, no GPU polling, no
/// foreground hook, no periodic anything.
///
/// Two WMI trace consumers, both push events:
///   Win32_ProcessStartTrace  - every process start, anywhere, any session
///   Win32_ProcessStopTrace   - every process exit (used to clear game PIDs
///                              and to evict PID caches, so PID reuse is safe)
///
/// Both require an elevated token. The supported install is a scheduled
/// task at system boot running as SYSTEM (see install.ps1), which is the
/// highest privilege there is and runs before any logon. If StartTrace
/// cannot be registered, WmiAvailable stays false and the supervisor
/// refuses to start llama-server (fail-safe: never leave a game fighting
/// the model over 6 GB of VRAM).
///
/// Classification of a single PID from a start event (first match wins):
///   1. games.txt (user list; hot-reloaded via FileSystemWatcher)
///   2. game_exes / game_roots in displacer.txt
///   3. Steam install dirs (loaded once at startup; optional)
///   4. Child of a known launcher (steam.exe etc.), excluding launcher
///      helpers living next to the launcher (e.g. steamwebhelper.exe).
/// Path / parent lookups are single-PID WMI queries made only when a start
/// event arrives - never an enumeration.
///
/// Known limitation, accepted by design: a game already running when the
/// detector starts produces no start event, so it is not seen. The boot
/// task starts before any logon, so in normal use this cannot happen.
/// </summary>
public sealed class GameDetector : IDisposable
{
    private readonly DisplacerConfig _cfg;
    private readonly AppLog _log;
    private readonly SteamGameDatabase _steam;
    private readonly GamesList _games;

    private readonly object _lock = new();
    private readonly Dictionary<int, GameHit> _gamePids = new();
    private readonly Dictionary<int, (string Name, string? Path)> _pidCache = new();
    private readonly Dictionary<int, int> _parentCache = new();

    private ManagementEventWatcher? _startWatcher, _stopWatcher;
    private FileSystemWatcher? _gamesWatcher;
    private bool _started, _disposed;
    private long _startEventsSeen;

    public event Action<GameHit>? GameDetected;
    public event Action<int>? GameProcessExited;

    public GameDetector(DisplacerConfig cfg, AppLog log, SteamGameDatabase steam,
        Func<int?>? _unused = null, bool _unused2 = false)
        : this(cfg, log, steam, new GamesList(cfg.GamesListFile, log)) { }

    public GameDetector(DisplacerConfig cfg, AppLog log, SteamGameDatabase steam, GamesList games)
    {
        _cfg = cfg; _log = log; _steam = steam; _games = games;
    }

    public bool WmiAvailable { get; private set; }
    public IReadOnlyCollection<GameHit> ActiveGames
    {
        get { lock (_lock) return _gamePids.Values.ToArray(); }
    }
    public int ActiveGameCount { get { lock (_lock) return _gamePids.Count; } }

    public void Start()
    {
        if (_started) return;
        _started = true;
        _games.ReloadIfChanged(force: true);
        if (_cfg.UseSteamLibrary) _steam.Refresh();
        else _log.Info("Steam library lookup disabled (use_steam_library=false).");
        WatchGamesFile();
        StartWmiWatchers();
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        try { _gamesWatcher?.Dispose(); } catch { }
        StopWmiWatchers();
    }

    // ---------- WMI trace consumers ----------

    private void StartWmiWatchers()
    {
        StartStartWatcher();
        if (!WmiAvailable) return;
        try
        {
            _stopWatcher = NewStopWatcher();
            _stopWatcher.Start();
            _log.Info("WMI Win32_ProcessStopTrace active.");
        }
        catch (Exception ex)
        {
            _log.Error($"WMI Win32_ProcessStopTrace unavailable: {ex.Message}. " +
                       "Game PIDs will only be cleared by a later start/stop event - " +
                       "relaunch will be delayed until the game process is gone and a " +
                       "new stop event is seen. (StartTrace is the critical one.)");
        }
    }

    private void StartStartWatcher()
    {
        try
        {
            _startWatcher = NewStartWatcher();
            _startWatcher.Start();
            WmiAvailable = true;
            _log.Info("WMI Win32_ProcessStartTrace active (all process starts, all sessions, no polling).");
        }
        catch (Exception ex)
        {
            WmiAvailable = false;
            _log.Error($"WMI Win32_ProcessStartTrace UNAVAILABLE: {ex.Message}. " +
                       "Requires an elevated token - run as SYSTEM via install.ps1 " +
                       "(ONSTART task). llama-server will NOT be started while detection is blind.");
        }
    }

    private ManagementEventWatcher NewStartWatcher()
    {
        var watcher = new ManagementEventWatcher(new WqlEventQuery("SELECT * FROM Win32_ProcessStartTrace"));
        watcher.EventArrived += (_, e) =>
        {
            try { OnProcessStarted(e); }
            catch (Exception ex) { _log.Error($"StartTrace handler threw: {ex.Message}"); }
        };
        return watcher;
    }

    private ManagementEventWatcher NewStopWatcher()
    {
        var watcher = new ManagementEventWatcher(new WqlEventQuery("SELECT * FROM Win32_ProcessStopTrace"));
        watcher.EventArrived += (_, e) =>
        {
            try { OnProcessStopped(e); }
            catch (Exception ex) { _log.Error($"StopTrace handler threw: {ex.Message}"); }
        };
        return watcher;
    }

    private void StopStartWatcher()
    {
        try { _startWatcher?.Stop(); _startWatcher?.Dispose(); } catch { }
        _startWatcher = null;
    }

    private void StopWmiWatchers()
    {
        StopStartWatcher();
        try { _stopWatcher?.Stop(); _stopWatcher?.Dispose(); } catch { }
        _stopWatcher = null;
    }

    private void OnProcessStarted(EventArrivedEventArgs e)
    {
        var name = e.NewEvent.Properties["ProcessName"]?.Value as string ?? "";
        uint pid;
        try { pid = Convert.ToUInt32(e.NewEvent.Properties["ProcessID"]?.Value ?? 0); }
        catch { return; }
        if (pid == 0) return;

        var seen = Interlocked.Increment(ref _startEventsSeen);
        if (seen <= 10 || seen % 100 == 0)
            _log.Debug($"WMI start event #{seen}: {name} (PID {pid})");
        if (pid == (uint)Environment.ProcessId) return;

        ClassifyPid((int)pid, name, "wmi-start");
    }

    private void OnProcessStopped(EventArrivedEventArgs e)
    {
        uint pid;
        try { pid = Convert.ToUInt32(e.NewEvent.Properties["ProcessID"]?.Value ?? 0); }
        catch { return; }
        if (pid == 0) return;
        lock (_lock)
        {
            _pidCache.Remove((int)pid);
            _parentCache.Remove((int)pid);
        }
        RemoveGame((int)pid, "wmi-stop");
    }

    // ---------- games.txt hot reload (event-driven, FileSystemWatcher) ----------

    private void WatchGamesFile()
    {
        var dir = Path.GetDirectoryName(_games.FilePath);
        if (string.IsNullOrEmpty(dir) || !Directory.Exists(dir)) return;
        try
        {
            _gamesWatcher = new FileSystemWatcher(dir, Path.GetFileName(_games.FilePath))
            {
                NotifyFilter = NotifyFilters.LastWrite | NotifyFilters.Size | NotifyFilters.FileName,
                EnableRaisingEvents = true,
            };
            _gamesWatcher.Changed += (_, _) => _games.ReloadIfChanged();
            _gamesWatcher.Created += (_, _) => _games.ReloadIfChanged();
            _gamesWatcher.Renamed += (_, _) => _games.ReloadIfChanged();
            _log.Info($"Watching {_games.FilePath} for changes (FileSystemWatcher).");
        }
        catch (Exception ex) { _log.Warn($"games.txt file watcher unavailable: {ex.Message}"); }
    }

    // ---------- Classification ----------

    private void ClassifyPid(int pid, string? hintName, string source)
    {
        if (pid <= 0 || pid == Environment.ProcessId) return;
        var (name, path) = Resolve(pid, hintName);
        var reason = Classify(path, name, pid);
        if (reason != null)
            FireGame(new GameHit(pid, name, path, source, reason));
        else if (_cfg.Verbose)
            _log.Debug($"[{source}] pid {pid} {name} {path ?? "(path unknown)"} - not a game");
    }

    /// <summary>Returns a reason string if this process is a game, else null.</summary>
    public string? Classify(string? exePath, string processName, int pid)
    {
        if (string.IsNullOrEmpty(processName)) return null;
        var baseName = Path.GetFileName(processName);
        // 1. games.txt - the user's own list (any game, Steam or not). Checked first.
        var listed = _games.Match(exePath, processName);
        if (listed != null) return listed;
        // 2. Explicit displacer.txt lists.
        if (_cfg.GameExes.Contains(baseName, StringComparer.OrdinalIgnoreCase))
            return $"exe '{baseName}' listed in game_exes";
        // 3. Steam install dirs (one-time startup load; optional).
        if (_cfg.UseSteamLibrary)
        {
            var root = _steam.MatchPath(exePath);
            if (root != null) return $"under Steam game dir '{root.Name}'";
        }
        if (!string.IsNullOrEmpty(exePath))
        {
            foreach (var gr in _cfg.GameRoots)
                if (exePath.StartsWith(gr.TrimEnd('\\') + "\\", StringComparison.OrdinalIgnoreCase))
                    return $"under game_root '{gr}'";
        }
        // 4. Launcher-child rule: spawned by steam.exe etc., but not a launcher
        //    helper (helpers live in the launcher's own directory, e.g. steamwebhelper.exe).
        if (pid > 0 && _cfg.LauncherExes.Count > 0)
        {
            var parentPid = GetParentPid(pid);
            if (parentPid > 0 && parentPid != pid)
            {
                var (parentName, parentPath) = Resolve(parentPid);
                if (_cfg.LauncherExes.Contains(Path.GetFileName(parentName), StringComparer.OrdinalIgnoreCase) &&
                    !string.IsNullOrEmpty(exePath) && !string.IsNullOrEmpty(parentPath))
                {
                    var parentDir = Path.GetDirectoryName(parentPath);
                    if (!exePath.StartsWith(parentDir + "\\", StringComparison.OrdinalIgnoreCase) &&
                        !IsWindowsPath(exePath))
                        return $"child of launcher '{parentName}'";
                }
            }
        }
        return null;
    }

    private static bool IsWindowsPath(string? path) =>
        !string.IsNullOrEmpty(path) && path.StartsWith(Environment.GetFolderPath(Environment.SpecialFolder.Windows),
            StringComparison.OrdinalIgnoreCase);

    private void FireGame(GameHit hit)
    {
        lock (_lock)
        {
            if (_gamePids.ContainsKey(hit.Pid)) return;
            _gamePids[hit.Pid] = hit;
        }
        _log.Warn($"GAME DETECTED via {hit.Source}: {hit.ProcessName} (PID {hit.Pid}) - {hit.Reason}");
        GameDetected?.Invoke(hit);
    }

    private void RemoveGame(int pid, string how)
    {
        lock (_lock)
        {
            if (!_gamePids.Remove(pid)) return;
        }
        _log.Info($"Game process gone ({how}): PID {pid}.");
        GameProcessExited?.Invoke(pid);
    }

    // ---------- Single-PID resolution (on demand only, never an enumeration) ----------

    private (string Name, string? Path) Resolve(int pid, string? hintName = null)
    {
        lock (_lock)
        {
            if (_pidCache.TryGetValue(pid, out var cached)) return cached;
        }
        string name = hintName ?? ""; string? path = null;
        try
        {
            using var p = Process.GetProcessById(pid);
            name = p.ProcessName + ".exe";
            try { path = p.MainModule?.FileName; } catch { path = null; }
        }
        catch { /* exited or access denied; fall back to WMI below */ }
        if (path == null)
        {
            try
            {
                using var searcher = new ManagementObjectSearcher(
                    $"SELECT Name, ExecutablePath FROM Win32_Process WHERE ProcessId={pid}");
                foreach (ManagementObject mo in searcher.Get())
                {
                    name = mo["Name"] as string ?? name;
                    path = mo["ExecutablePath"] as string;
                    break;
                }
            }
            catch { }
        }
        lock (_lock) _pidCache[pid] = (name, path);
        return (name, path);
    }

    private int GetParentPid(int pid)
    {
        lock (_lock) if (_parentCache.TryGetValue(pid, out var cached)) return cached;
        var parent = 0;
        try
        {
            using var searcher = new ManagementObjectSearcher(
                $"SELECT ParentProcessId FROM Win32_Process WHERE ProcessId={pid}");
            foreach (ManagementObject mo in searcher.Get())
            {
                parent = Convert.ToInt32(mo["ParentProcessId"] ?? 0);
                break;
            }
        }
        catch { }
        lock (_lock) _parentCache[pid] = parent;
        return parent;
    }

    // Test hook (used by --selftest).
    public string? ClassifyForTest(string? exePath, string processName) => Classify(exePath, processName, 0);
}
