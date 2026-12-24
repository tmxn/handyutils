using System.Text.RegularExpressions;
using Microsoft.Win32;

namespace DisplacerLlama;

/// <summary>
/// Discovers Steam libraries (registry + libraryfolders.vdf) and maps every
/// installed app to its install directory (appmanifest_*.acf `installdir`).
/// Any process whose executable lives under one of those directories is a game,
/// whatever its exe name is. Falls back to enumerating steamapps\common\\*.
/// </summary>
public sealed class SteamGameDatabase
{
    public sealed record GameRoot(string AppId, string Name, string Dir);

    private static readonly string[] NonGameDirs =
    {
        "Steamworks Shared", "Steam Controller Configs", "Steamworks",
    };

    private readonly DisplacerConfig _cfg;
    private readonly AppLog _log;
    private readonly object _lock = new();
    private List<GameRoot> _roots = new();

    public SteamGameDatabase(DisplacerConfig cfg, AppLog log) { _cfg = cfg; _log = log; }

    public IReadOnlyList<GameRoot> Roots { get { lock (_lock) return _roots; } }
    public int GameCount => Roots.Count;

    public void Refresh()
    {
        try
        {
            var roots = new List<GameRoot>();
            foreach (var library in DiscoverLibraries())
            {
                var steamapps = Path.Combine(library, "steamapps");
                if (!Directory.Exists(steamapps)) continue;

                var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (var acf in Directory.EnumerateFiles(steamapps, "appmanifest_*.acf"))
                {
                    var (appid, name, installdir) = ParseAcf(acf);
                    if (installdir == null || IsNonGame(installdir)) continue;
                    var dir = Path.Combine(steamapps, "common", installdir);
                    if (!seen.Add(dir)) continue;
                    roots.Add(new GameRoot(appid, name ?? installdir, dir));
                }
                // Fallback: any common\\* subdir not already claimed by a manifest.
                var common = Path.Combine(steamapps, "common");
                if (Directory.Exists(common))
                {
                    foreach (var sub in Directory.EnumerateDirectories(common))
                    {
                        var name = Path.GetFileName(sub)!;
                        if (IsNonGame(name) || seen.Contains(sub)) continue;
                        roots.Add(new GameRoot("", name, sub));
                    }
                }
            }
            lock (_lock) _roots = roots;
            _log.Info($"Steam libraries scanned: {roots.Count} game install dir(s) known.");
        }
        catch (Exception ex)
        {
            _log.Error($"Steam library scan failed: {ex.Message} (game detection will use other rules)");
        }
    }

    /// <summary>Returns the game whose install dir contains <paramref name="exePath"/>, or null.</summary>
    public GameRoot? MatchPath(string? exePath)
    {
        if (string.IsNullOrEmpty(exePath)) return null;
        string full;
        try { full = Path.GetFullPath(exePath); } catch { return null; }
        lock (_lock)
        {
            foreach (var root in _roots)
            {
                // Boundary-aware prefix check: root must be a whole parent directory.
                if (full.StartsWith(root.Dir + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
                    return root;
            }
        }
        return null;
    }

    public bool IsUnderGameRoot(string? exePath) => MatchPath(exePath) != null;

    private static bool IsNonGame(string name) =>
        NonGameDirs.Contains(name, StringComparer.OrdinalIgnoreCase);

    private List<string> DiscoverLibraries()
    {
        var libraries = new List<string>();
        if (!string.IsNullOrWhiteSpace(_cfg.SteamPath) && Directory.Exists(_cfg.SteamPath))
            libraries.Add(_cfg.SteamPath);

        var steamPath = _cfg.SteamPath;
        if (string.IsNullOrWhiteSpace(steamPath))
        {
            try
            {
                using var key = Registry.CurrentUser.OpenSubKey(@"Software\Valve\Steam");
                steamPath = key?.GetValue("SteamPath") as string ?? "";
                if (!string.IsNullOrWhiteSpace(steamPath))
                    steamPath = steamPath.Replace('/', '\\');
            }
            catch { /* registry optional */ }
        }

        if (!string.IsNullOrWhiteSpace(steamPath) && Directory.Exists(steamPath))
        {
            libraries.Add(steamPath);
            var vdf = Path.Combine(steamPath, "steamapps", "libraryfolders.vdf");
            if (File.Exists(vdf))
            {
                foreach (Match m in Regex.Matches(File.ReadAllText(vdf), "\"path\"\\s+\"((?:[^\"\\\\]|\\\\.)*)\""))
                {
                    var p = m.Groups[1].Value.Replace("\\\\", "\\");
                    if (Directory.Exists(p) && !libraries.Contains(p, StringComparer.OrdinalIgnoreCase))
                        libraries.Add(p);
                }
            }
        }

        // Last resorts, only if steam.exe actually lives there.
        foreach (var candidate in new[]
                 {
                     @"C:\Program Files (x86)\Steam",
                     @"C:\Program Files\Steam",
                 })
        {
            if (File.Exists(Path.Combine(candidate, "steam.exe")) &&
                !libraries.Contains(candidate, StringComparer.OrdinalIgnoreCase))
                libraries.Add(candidate);
        }
        return libraries;
    }

    private static (string AppId, string? Name, string? InstallDir) ParseAcf(string path)
    {
        var text = File.ReadAllText(path);
        return (
            Regex.Match(text, "\"appid\"\\s+\"([^\"]+)\"").Groups[1].Value,
            Regex.Match(text, "\"name\"\\s+\"([^\"]+)\"").Groups[1].Value,
            Regex.Match(text, "\"installdir\"\\s+\"([^\"]+)\"").Groups[1].Value
        );
    }
}
