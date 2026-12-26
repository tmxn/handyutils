using System.Diagnostics;
using System.Drawing;
using System.Windows.Forms;

namespace DisplacerLlama;

internal static class Program
{
    [STAThread]
    static int Main(string[] args)
    {
        var baseDir = AppContext.BaseDirectory;
        if (args.Contains("--version"))
        {
            Console.WriteLine("displacer_llama 2.0.0 (WMI-only)");
            return 0;
        }
        if (args.Contains("--selftest")) return SelfTest();
        var cfg = DisplacerConfig.Load(baseDir);
        var log = new AppLog(cfg.LogFile, cfg.MaxLogLines, toConsole: false);
        if (args.Contains("--dry-run")) return DryRun(cfg, log);
        if (args.Contains("--tray")) { RunTray(cfg, log); return 0; }
        // Default: headless daemon. This is what the ONSTART scheduled task
        // (run as SYSTEM, before any logon) launches. No console, no UI,
        // no scans - WMI events only.
        return RunHeadless(cfg, log);
    }

    private static int DryRun(DisplacerConfig cfg, AppLog log)
    {
        var steam = new SteamGameDatabase(cfg, log);
        if (cfg.UseSteamLibrary) steam.Refresh();
        var games = new GamesList(cfg.GamesListFile, log);
        games.ReloadIfChanged(force: true);
        Console.WriteLine($"displacer_llama dry-run - base dir: {cfg.BaseDir}");
        Console.WriteLine($"llama config: {cfg.LlamaConfigFile} (exists: {File.Exists(cfg.LlamaConfigFile)})");
        Console.WriteLine($"games.txt entries: {games.EntryCount}");
        Console.WriteLine($"Steam game install dirs: {steam.GameCount}");
        foreach (var r in steam.Roots.Take(20))
            Console.WriteLine($"  [{r.AppId}] {r.Name} -> {r.Dir}");
        if (steam.GameCount > 20) Console.WriteLine($"  ... and {steam.GameCount - 20} more");
        Console.WriteLine("Detection: WMI Win32_ProcessStartTrace / Win32_ProcessStopTrace only. No scans, no GPU polling.");
        return 0;
    }

    private static int RunHeadless(DisplacerConfig cfg, AppLog log)
    {
        log.Info("displacer_llama headless daemon starting (WMI-only detection).");
        var steam = new SteamGameDatabase(cfg, log);
        var detector = new GameDetector(cfg, log, steam);
        using var power = new PowerMonitor(log);
        using (var supervisor = new LlamaSupervisor(cfg, log, detector))
        {
            using var cts = new CancellationTokenSource();
            Console.CancelKeyPress += (_, e) => { e.Cancel = true; cts.Cancel(); };
            power.Suspending += r => supervisor.OnSuspending(r);
            power.Resuming += r => supervisor.OnResuming(r);
            power.ShuttingDown += r => supervisor.OnShuttingDown(r);
            detector.Start();
            power.Start(); // kill llama-server before suspend/shutdown, relaunch on resume
            if (!detector.WmiAvailable)
            {
                log.Error("WMI StartTrace unavailable - daemon will stay up but never start llama-server. " +
                          "Check it is running as SYSTEM (install.ps1 ONSTART task) or elevated.");
            }
            supervisor.Start();
            var sw = Stopwatch.StartNew();
            while (!cts.Token.IsCancellationRequested)
            {
                supervisor.Tick(); // 1 Hz state machine only: relaunch delay / crash retry.
                                   // This checks in-memory state, never enumerates processes.
                Thread.Sleep(1000);
            }
            log.Info($"Headless daemon stopped after {sw.Elapsed}.");
        }
        detector.Dispose();
        return 0;
    }

    private static void RunTray(DisplacerConfig cfg, AppLog log)
    {
        ApplicationConfiguration.Initialize();
        var steam = new SteamGameDatabase(cfg, log);
        var det = new GameDetector(cfg, log, steam);
        var power = new PowerMonitor(log);
        var supervisor = new LlamaSupervisor(cfg, log, det);
        power.Suspending += r => supervisor.OnSuspending(r);
        power.Resuming += r => supervisor.OnResuming(r);
        power.ShuttingDown += r => supervisor.OnShuttingDown(r);
        power.Start();

        var icon = new NotifyIcon
        {
            Icon = SystemIcons.Application,
            Text = "displacer_llama",
            Visible = true,
        };
        var menu = new ContextMenuStrip();
        var statusItem = menu.Items.Add("Status: starting...", null, null)!;
        statusItem.Enabled = false;
        menu.Items.Add("Show log", null, (_, _) => ShowLog(log));
        menu.Items.Add("Restart llama-server now", null, (_, _) => supervisor.RestartNow());
        var pauseItem = new ToolStripMenuItem("Pause displacement");
        pauseItem.Click += (_, _) => TogglePause(supervisor, pauseItem);
        menu.Items.Add(pauseItem);
        menu.Items.Add("Force-kill llama-server", null, (_, _) => supervisor.ForceKill());
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add("Exit (kills llama-server)", null, (_, _) => Shutdown(supervisor, det, power, icon));
        icon.ContextMenuStrip = menu;
        icon.DoubleClick += (_, _) => ShowLog(log);

        det.Start();
        supervisor.Start();

        var watchdog = new System.Windows.Forms.Timer { Interval = 1000 };
        watchdog.Tick += (_, _) =>
        {
            supervisor.Tick(); // UI thread: safe to touch NotifyIcon here
            statusItem.Text = $"Status: {supervisor.State}" +
                (det.ActiveGameCount > 0 ? $" - {det.ActiveGameCount} game process(es) active" : "");
            icon.Text = $"displacer_llama - {supervisor.State}";
        };
        watchdog.Start();

        Application.ApplicationExit += (_, _) => Shutdown(supervisor, det, power, icon);
        Application.Run();
    }

    private static ConsoleForm? _consoleForm;
    private static void ShowLog(AppLog log)
    {
        _consoleForm ??= new ConsoleForm(log);
        _consoleForm.Show();
        _consoleForm.BringToFront();
        _consoleForm.Focus();
    }

    private static void TogglePause(LlamaSupervisor supervisor, ToolStripMenuItem item)
    {
        var paused = supervisor.State == LlamaState.Paused;
        supervisor.Pause(!paused);
        item.Text = paused ? "Pause displacement" : "Resume displacement";
    }

    private static void Shutdown(LlamaSupervisor supervisor, GameDetector detector, PowerMonitor power, NotifyIcon icon)
    {
        try { supervisor.Dispose(); } catch { }
        try { detector.Dispose(); } catch { }
        try { power.Dispose(); } catch { }
        icon.Visible = false;
        icon.Dispose();
        if (Application.MessageLoop) Application.Exit();
        else Environment.Exit(0);
    }

    // ---------------- self-test: pure parsing / classification logic ----------------

    private static int SelfTest()
    {
        var failures = 0;
        void Check(bool ok, string name)
        {
            Console.WriteLine($"{(ok ? "PASS" : "FAIL")}: {name}");
            if (!ok) failures++;
        }

        // Command-line tokeniser (CommandLineToArgvW rules).
        var tokens = LlamaCommandParser.Tokenize(@"C:\llama\llama-server.exe -m ""C:\models\a b.gguf"" --port 8080 -ot ""per_layer\.weight=CUDA0""");
        Check(tokens.Count == 7, "tokeniser: quoted paths + escapes");
        Check(tokens[1] == "-m" && tokens[2] == @"C:\models\a b.gguf", "tokeniser: quoted model path preserved");
        Check(tokens[6] == @"per_layer\.weight=CUDA0", "tokeniser: escaped dot preserved");

        var cmd = LlamaCommandParser.Parse(
            @"%USERPROFILE%\llama\llama-server.exe -m ""C:\m.gguf"" --port=9090", @"C:\base");
        Check(cmd.Port == 9090, "port extraction from --port=<n>");
        Check(cmd.ExePath.EndsWith(@"\llama\llama-server.exe") && !cmd.ExePath.Contains("%USERPROFILE%"),
              "exe path env-expanded");

        var cmd2 = LlamaCommandParser.Parse(@"llama-server.exe --port 8081", @"C:\base\sub");
        Check(cmd2.ExePath == @"C:\base\sub\llama-server.exe" && cmd2.Port == 8081,
              "relative exe resolved against config dir, --port <n>");

        // VDF libraryfolders parsing is exercised via SteamGameDatabase on a
        // synthetic tree in a temp dir.
        var temp = Path.Combine(Path.GetTempPath(), "displacer_selftest");
        try { Directory.Delete(temp, true); } catch { }
        var steamRoot = Path.Combine(temp, "Steam");
        var common = Path.Combine(steamRoot, "steamapps", "common", "Test Game");
        Directory.CreateDirectory(common);
        File.WriteAllText(Path.Combine(steamRoot, "steamapps", "appmanifest_12345.acf"),
            "\"AppState\"\n{\n\t\"appid\"\t\t\"12345\"\n\t\"name\"\t\t\"Test Game\"\n\t\"installdir\"\t\t\"Test Game\"\n}");
        File.WriteAllText(Path.Combine(steamRoot, "steamapps", "libraryfolders.vdf"),
            "\"libraryfolders\"\n{\n\t\"0\"\n\t{\n\t\t\"path\"\t\t\"C:\\\\NonExistentSteamForTest\"\n\t}\n}");
        var log = new AppLog(Path.Combine(temp, "test.log"));
        var cfg = new DisplacerConfig(temp) { SteamPath = steamRoot };
        var db = new SteamGameDatabase(cfg, log);
        db.Refresh();
        Check(db.Roots.Any(r => r.AppId == "12345" && r.Name == "Test Game"),
              "Steam manifest discovery finds synthetic game");
        Check(db.IsUnderGameRoot(Path.Combine(common, "game.exe")), "path inside game dir classified as game");
        Check(!db.IsUnderGameRoot(Path.Combine(temp, "Steam", "steam.exe")), "steam.exe itself is not a game");
        Check(!db.IsUnderGameRoot(Path.Combine(common + "Evil", "x.exe")), "prefix boundary: sibling dir not matched");

        // games.txt: bare name, exact path, and directory entries.
        var crashDir = Path.Combine(temp, "Crash Bandicoot");
        Directory.CreateDirectory(crashDir);
        File.WriteAllText(Path.Combine(temp, "games.txt"),
            "# comment\nCrashBandicootNSaneTrilogy.exe\n" + crashDir + "\\\n");
        var games = new GamesList(Path.Combine(temp, "games.txt"), log);
        games.ReloadIfChanged(force: true);
        Check(games.Match(@"D:\Anywhere\CrashBandicootNSaneTrilogy.exe", "CrashBandicootNSaneTrilogy.exe") != null,
              "games.txt: bare exe name matches anywhere");
        Check(games.Match(Path.Combine(crashDir, "helper.exe"), "helper.exe") != null,
              "games.txt: directory entry matches nested exe");
        Check(games.Match(@"C:\Windows\System32\notepad.exe", "notepad.exe") == null,
              "games.txt: unrelated exe not matched");

        // Detector classification via game_exes / game_roots (no WMI needed).
        var det = new GameDetector(cfg, log, db, games);
        cfg.GameExes.Add("MyStandaloneGame.exe");
        Check(det.ClassifyForTest(@"D:\games\MyStandaloneGame.exe", "MyStandaloneGame.exe") != null,
              "game_exes basename match");
        Check(det.ClassifyForTest(@"C:\Windows\System32\notepad.exe", "notepad.exe") == null,
              "system exe not classified as game");
        Check(det.ClassifyForTest(Path.Combine(common, "game.exe"), "game.exe") != null,
              "Steam-dir path classified as game");

        // Power-event classification (pure, no system calls).
        Check(PowerMonitor.IsSuspendBroadcast(0x0004) && !PowerMonitor.IsSuspendBroadcast(0x0007),
              "power: PBT_APMSUSPEND is suspend, resume code is not");
        Check(PowerMonitor.IsResumeBroadcast(0x0007) && PowerMonitor.IsResumeBroadcast(0x0008)
              && PowerMonitor.IsResumeBroadcast(0x0012),
              "power: PBT_APMRESUME* are resumes");
        Check(PowerMonitor.IsSuspendEventType(4) && !PowerMonitor.IsSuspendEventType(7),
              "power: WMI EventType 4 is entering suspend");
        Check(PowerMonitor.IsResumeEventType(7) && PowerMonitor.IsResumeEventType(18)
              && !PowerMonitor.IsResumeEventType(4),
              "power: WMI EventType 7/18 are resumes");

        try { Directory.Delete(temp, true); } catch { }
        Console.WriteLine(failures == 0 ? "SELFTEST OK" : $"SELFTEST FAILED ({failures})");
        return failures == 0 ? 0 : 1;
    }
}
