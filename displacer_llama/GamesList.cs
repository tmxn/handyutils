namespace DisplacerLlama;

/// <summary>
/// User-maintained game list in games.txt (next to the exe). One entry per line;
/// # / ; comment lines and blanks are ignored. Three entry kinds:
///   CrashBandicootNSaneTrilogy.exe          bare exe name, any location
///   D:\Data\...\CrashBandicootNSaneTrilogy.exe  exact path
///   D:\Data\Crash Bandicoot N. Sane Trilogy by xatab\   directory: any exe under it
/// Environment variables are expanded. Reloaded automatically when the file
/// changes, so no restart is needed to add a game.
/// </summary>
public sealed class GamesList
{
    private readonly string _path;
    private readonly AppLog _log;
    private readonly object _lock = new();
    private HashSet<string> _exeNames = new(StringComparer.OrdinalIgnoreCase);
    private HashSet<string> _exactPaths = new(StringComparer.OrdinalIgnoreCase);
    private List<string> _dirs = new();
    private DateTime _lastWrite = DateTime.MinValue;
    private bool _loaded;

    public GamesList(string path, AppLog log) { _path = path; _log = log; }

    public string FilePath => _path;

    public int EntryCount { get { lock (_lock) return _exeNames.Count + _exactPaths.Count + _dirs.Count; } }

    public void ReloadIfChanged(bool force = false)
    {
        try
        {
            if (!File.Exists(_path))
            {
                if (_loaded && !force) return;
                lock (_lock) { _exeNames.Clear(); _exactPaths.Clear(); _dirs.Clear(); }
                _loaded = true;
                return;
            }
            var write = File.GetLastWriteTimeUtc(_path);
            if (!force && write == _lastWrite) return;
            _lastWrite = write;

            var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var exact = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var dirs = new List<string>();
            foreach (var raw in File.ReadAllLines(_path))
            {
                var line = raw.Trim();
                if (line.Length == 0 || line.StartsWith('#') || line.StartsWith(';')) continue;
                var expanded = Environment.ExpandEnvironmentVariables(line.Trim('"'));
                if (expanded.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
                {
                    if (expanded.Contains(Path.DirectorySeparatorChar) || expanded.Contains(Path.AltDirectorySeparatorChar))
                    {
                        try { exact.Add(Path.GetFullPath(expanded)); } catch { exact.Add(expanded); }
                    }
                    else names.Add(Path.GetFileName(expanded));
                }
                else
                {
                    var dir = expanded.TrimEnd('\\', '/');
                    try { dir = Path.GetFullPath(dir); } catch { }
                    dirs.Add(dir + Path.DirectorySeparatorChar);
                }
            }
            lock (_lock) { _exeNames = names; _exactPaths = exact; _dirs = dirs; }
            _loaded = true;
            _log.Info($"games.txt loaded: {names.Count} exe name(s), {exact.Count} exact path(s), {dirs.Count} director(y/ies).");
        }
        catch (Exception ex) { _log.Warn($"games.txt reload failed: {ex.Message}"); }
    }

    /// <summary>Returns a reason string if this process matches games.txt, else null.</summary>
    public string? Match(string? exePath, string processName)
    {
        if (string.IsNullOrEmpty(processName)) return null;
        var baseName = Path.GetFileName(processName);
        lock (_lock)
        {
            if (_exeNames.Contains(baseName)) return $"exe '{baseName}' listed in games.txt";
            if (!string.IsNullOrEmpty(exePath))
            {
                string full;
                try { full = Path.GetFullPath(exePath); } catch { full = exePath; }
                if (_exactPaths.Contains(full)) return $"path '{full}' listed in games.txt";
                foreach (var dir in _dirs)
                    if (full.StartsWith(dir, StringComparison.OrdinalIgnoreCase))
                        return $"under games.txt directory '{dir.TrimEnd('\\')}'";
            }
        }
        return null;
    }
}
