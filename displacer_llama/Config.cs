using System.Text;

namespace DisplacerLlama;

/// <summary>Watcher settings, read from displacer.txt (key=value). All values have sane defaults.</summary>
public sealed class DisplacerConfig
{
    public string BaseDir { get; }
    public string LlamaConfigFile { get; }
    public string GamesListFile { get; }
    public string LogFile { get; set; } = "displacer.log";

    // Detection is WMI-only (Win32_ProcessStartTrace/StopTrace). There is
    // deliberately no process scanning, GPU polling, or foreground hook.
    public bool UseSteamLibrary { get; set; } = true;    // optional classifier, loaded once at startup
    public double RelaunchDelaySeconds { get; set; } = 5.0; // game-free time before relaunch
    // One-time delay before each launch, especially after boot/resume while
    // the NVIDIA driver is still initializing. This is not GPU polling.
    public double StartupDelaySeconds { get; set; } = 15.0;
    public int KillTimeoutSeconds { get; set; } = 2;
    public int HealthTimeoutSeconds { get; set; } = 120;
    public string SteamPath { get; set; } = "";          // empty = auto-detect via registry

    public List<string> GameRoots { get; } = new();      // extra dirs treated as game installs
    public List<string> GameExes { get; } = new();       // exe basenames that are games
    public List<string> LauncherExes { get; } = new()    // a child of one of these is a game
    {
        "steam.exe", "Battle.net.exe", "Battle.net Launcher.exe",
        "UbisoftGameLauncher.exe", "UbisoftGameLauncher64.exe", "EpicGamesLauncher.exe",
        "GOG Galaxy.exe", "Origin.exe", "RiotClientServices.exe", "rockstargameslauncher.exe",
    };

    public bool AutostartLlama { get; set; } = true;
    // Kill llama-server BEFORE suspend/shutdown so Windows has no GPU
    // context to preserve (no hybrid-sleep/hibernate RAM+VRAM dump).
    // Relaunch happens automatically on resume.
    public bool KillOnSuspend { get; set; } = true;
    public bool KillOnShutdown { get; set; } = true;
    public bool Verbose { get; set; }
    public bool LogLlamaOutput { get; set; } = true; // capture CUDA/model-load errors even when verbose=false
    public int MaxLogLines { get; set; } = 500;

    public DisplacerConfig(string baseDir)
    {
        BaseDir = baseDir;
        LlamaConfigFile = Path.Combine(baseDir, "llama.txt");
        GamesListFile = Path.Combine(baseDir, "games.txt");
        LogFile = Path.Combine(baseDir, LogFile);
    }

    public static DisplacerConfig Load(string baseDir)
    {
        var cfg = new DisplacerConfig(baseDir);
        var path = Path.Combine(baseDir, "displacer.txt");
        if (!File.Exists(path)) return cfg;
        foreach (var raw in File.ReadAllLines(path))
        {
            var line = raw.Trim();
            if (line.Length == 0 || line.StartsWith('#') || line.StartsWith(';')) continue;
            var eq = line.IndexOf('=');
            if (eq <= 0) continue;
            var key = line[..eq].Trim().ToLowerInvariant();
            var val = line[(eq + 1)..].Trim();
            switch (key)
            {
                case "use_steam_library": cfg.UseSteamLibrary = ParseBool(val, cfg.UseSteamLibrary); break;
                case "relaunch_delay_seconds": if (double.TryParse(val, out var d3)) cfg.RelaunchDelaySeconds = Math.Clamp(d3, 0, 300); break;
                case "startup_delay_seconds": if (double.TryParse(val, out var d4)) cfg.StartupDelaySeconds = Math.Clamp(d4, 0, 300); break;
                case "kill_timeout_seconds": if (int.TryParse(val, out var i3)) cfg.KillTimeoutSeconds = Math.Clamp(i3, 1, 10); break;
                case "health_timeout_seconds": if (int.TryParse(val, out var i4)) cfg.HealthTimeoutSeconds = Math.Clamp(i4, 10, 600); break;
                case "steam_path": cfg.SteamPath = Expand(val); break;
                case "game_roots": cfg.GameRoots.AddRange(SplitList(val).Select(Expand)); break;
                case "game_exes": cfg.GameExes.AddRange(SplitList(val)); break;
                case "launcher_exes": cfg.LauncherExes.Clear(); cfg.LauncherExes.AddRange(SplitList(val)); break;
                case "autostart_llama": cfg.AutostartLlama = ParseBool(val, cfg.AutostartLlama); break;
                case "kill_on_suspend": cfg.KillOnSuspend = ParseBool(val, cfg.KillOnSuspend); break;
                case "kill_on_shutdown": cfg.KillOnShutdown = ParseBool(val, cfg.KillOnShutdown); break;
                case "verbose": cfg.Verbose = ParseBool(val, cfg.Verbose); break;
                case "log_llama_output": cfg.LogLlamaOutput = ParseBool(val, cfg.LogLlamaOutput); break;
                case "max_log_lines": if (int.TryParse(val, out var i5)) cfg.MaxLogLines = Math.Clamp(i5, 50, 5000); break;
                case "log_file": cfg.LogFile = Path.IsPathRooted(val) ? Expand(val) : Path.Combine(baseDir, Expand(val)); break;
            }
        }
        return cfg;
    }

    private static bool ParseBool(string v, bool fallback) =>
        v.Equals("true", StringComparison.OrdinalIgnoreCase) || v.Equals("yes", StringComparison.OrdinalIgnoreCase) || v == "1"
            ? true
            : v.Equals("false", StringComparison.OrdinalIgnoreCase) || v.Equals("no", StringComparison.OrdinalIgnoreCase) || v == "0" ? false : fallback;

    private static IEnumerable<string> SplitList(string v) =>
        v.Split(new[] { ',', ';' }, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

    private static string Expand(string v) => Environment.ExpandEnvironmentVariables(v.Trim('"'));
}

/// <summary>
/// The llama-server invocation, read from llama.txt: a single command line
/// (exe first, rest are arguments) exactly like run_llama_gemma.bat.
/// Comment (# / ;) and blank lines are ignored; relative exe paths resolve
/// against the directory containing llama.txt.
/// </summary>
public sealed record LlamaCommand(string ExePath, IReadOnlyList<string> Args, int Port);

public static class LlamaCommandParser
{
    public static string ReadCommandLine(string path)
    {
        foreach (var raw in File.ReadAllLines(path))
        {
            var line = raw.Trim();
            if (line.Length == 0 || line.StartsWith('#') || line.StartsWith(';')) continue;
            return line;
        }
        throw new InvalidOperationException($"No command line found in {path}");
    }

    public static LlamaCommand Parse(string commandLine, string baseDir)
    {
        var tokens = Tokenize(commandLine);
        if (tokens.Count == 0) throw new InvalidOperationException("Empty llama command line");
        var exe = Environment.ExpandEnvironmentVariables(tokens[0].Trim('"'));
        if (!Path.IsPathRooted(exe)) exe = Path.GetFullPath(Path.Combine(baseDir, exe));
        var port = 8080;
        for (var i = 1; i < tokens.Count; i++)
        {
            if (tokens[i] is "--port" or "-port" && i + 1 < tokens.Count && int.TryParse(tokens[i + 1], out var p)) port = p;
            else if (tokens[i].StartsWith("--port=", StringComparison.OrdinalIgnoreCase) &&
                     int.TryParse(tokens[i]["--port=".Length..], out var p2)) port = p2;
        }
        return new LlamaCommand(exe, tokens.Skip(1).ToList(), port);
    }

    public static LlamaCommand Load(string path)
    {
        var baseDir = Path.GetDirectoryName(Path.GetFullPath(path)) ?? ".";
        return Parse(ReadCommandLine(path), baseDir);
    }

    /// <summary>CommandLineToArgvW-compatible tokeniser (backslash/quote rules).</summary>
    public static List<string> Tokenize(string s)
    {
        var result = new List<string>();
        var current = new StringBuilder();
        var inQuotes = false;
        var hasToken = false;
        for (var i = 0; i < s.Length; i++)
        {
            var c = s[i];
            if (c == '\\')
            {
                var j = i;
                while (j < s.Length && s[j] == '\\') j++;
                var run = j - i;
                if (j < s.Length && s[j] == '"')
                {
                    current.Append('\\', run / 2);
                    if (run % 2 == 1) current.Append('"'); else inQuotes = !inQuotes;
                    hasToken = true;
                    i = j;
                }
                else
                {
                    current.Append('\\', run);
                    hasToken = true;
                    i = j - 1;
                }
            }
            else if (c == '"')
            {
                inQuotes = !inQuotes;
                hasToken = true;
            }
            else if ((c is ' ' or '\t') && !inQuotes)
            {
                if (hasToken) { result.Add(current.ToString()); current.Clear(); hasToken = false; }
            }
            else
            {
                current.Append(c);
                hasToken = true;
            }
        }
        if (hasToken) result.Add(current.ToString());
        return result;
    }
}
