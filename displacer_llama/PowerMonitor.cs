using System.Management;
using System.Runtime.InteropServices;

namespace DisplacerLlama;

/// <summary>
/// Power-event detection, event-driven only (no polling):
///   1. WM_POWERBROADCAST to a hidden window (PBT_APMSUSPEND / resume) -
///      the canonical way; works in the interactive session.
///   2. WMI Win32_PowerManagementEvent push events (root\CIMV2) -
///      works in session 0 (SYSTEM, no desktop), same style as the
///      ProcessStartTrace watchers.
///   3. Console control handlers (CTRL_SHUTDOWN / CTRL_LOGOFF) - best
///      effort; a no-op when the daemon has no console attached.
///
/// All three fire the same events; the supervisor deduplicates by state,
/// so multiple sources reporting one suspend is harmless. The point is
/// speed: a suspend broadcast arrives BEFORE Windows preserves GPU state,
/// so killing llama-server in the handler leaves nothing for the driver
/// to save into hiberfil.sys / hybrid-sleep RAM dump.
/// </summary>
public sealed class PowerMonitor : IDisposable
{
    public event Action<string>? Suspending;   // reason, e.g. "WM_POWERBROADCAST PBT_APMSUSPEND"
    public event Action<string>? Resuming;
    public event Action<string>? ShuttingDown;

    private readonly AppLog _log;
    private ManagementEventWatcher? _wmiWatcher;
    private Thread? _windowThread;
    private IntPtr _window = IntPtr.Zero;
    private bool _started, _disposed;

    public bool WmiActive { get; private set; }
    public bool WindowActive { get; private set; }

    public PowerMonitor(AppLog log) { _log = log; _instance = this; }

    // ---- classification helpers (pure, unit-testable) ----
    public static bool IsSuspendBroadcast(uint wParam) => wParam is 0x0004; // PBT_APMSUSPEND
    public static bool IsResumeBroadcast(uint wParam) => wParam is 0x0007 or 0x0008 or 0x0012; // RESUMESUSPEND / RESUMESTANDBY / RESUMEAUTOMATIC
    // Documented Win32_PowerManagementEvent values (root\CIMV2):
    // 4 = Entering Suspend, 7 = Resume from Suspend, 18 = Resume Automatic.
    public static bool IsSuspendEventType(uint eventType) => eventType == 4;
    public static bool IsResumeEventType(uint eventType) => eventType is 7 or 18;

    public void Start()
    {
        if (_started) return;
        _started = true;
        StartWmi();
        StartHiddenWindow();
        RegisterConsoleHandlers();
        _log.Info($"Power monitor active: WMI={(WmiActive ? "yes" : "no")} hidden-window={(WindowActive ? "yes" : "no")} console-handler=registered.");
    }

    private void StartWmi()
    {
        try
        {
            _wmiWatcher = new ManagementEventWatcher(
                new ManagementScope("root\\CIMV2"),
                new WqlEventQuery("SELECT * FROM Win32_PowerManagementEvent"));
            _wmiWatcher.EventArrived += (_, e) =>
            {
                try
                {
                    uint type = Convert.ToUInt32(e.NewEvent.Properties["EventType"]?.Value ?? 0);
                    if (IsSuspendEventType(type)) Suspending?.Invoke($"WMI Win32_PowerManagementEvent EventType={type}");
                    else if (IsResumeEventType(type)) Resuming?.Invoke($"WMI Win32_PowerManagementEvent EventType={type}");
                    else _log.Debug($"Power event EventType={type} (scheme change etc.) ignored.");
                }
                catch (Exception ex) { _log.Error($"Power WMI handler threw: {ex.Message}"); }
            };
            _wmiWatcher.Start();
            WmiActive = true;
            _log.Info("WMI Win32_PowerManagementEvent active (root\\CIMV2).");
        }
        catch (Exception ex)
        {
            WmiActive = false;
            _log.Warn($"WMI Win32_PowerManagementEvent unavailable: {ex.Message}. " +
                      "Relying on WM_POWERBROADCAST / console handlers for suspend detection.");
        }
    }

    // ---- hidden window: message pump on its own thread ----
    private void StartHiddenWindow()
    {
        _windowThread = new Thread(WindowLoop) { IsBackground = true, Name = "power-window" };
        _windowThread.Start();
        // Window creation is asynchronous on the pump thread; give it a
        // brief moment so WindowActive reflects reality in the log line.
        for (int i = 0; i < 20 && _window == IntPtr.Zero && !_disposed; i++) Thread.Sleep(50);
        WindowActive = _window != IntPtr.Zero;
        if (!WindowActive)
            _log.Warn("Hidden power window could not be created (session 0 has no desktop?). " +
                      "Suspend detection relies on WMI PowerManagementEvent.");
    }

    private WndProcDelegate? _wndProc; // kept alive for the window's lifetime

    private void WindowLoop()
    {
        try
        {
            _wndProc = WndProc;
            var wc = new WNDCLASS { lpszClassName = "DisplacerPowerWindow", lpfnWndProc = Marshal.GetFunctionPointerForDelegate(_wndProc) };
            RegisterClass(ref wc);
            _window = CreateWindowEx(0, "DisplacerPowerWindow", "", 0, 0, 0, 0, 0,
                new IntPtr(-1), IntPtr.Zero, IntPtr.Zero, IntPtr.Zero);
            if (_window == IntPtr.Zero) return;
            var msg = new MSG();
            while (GetMessage(out msg, IntPtr.Zero, 0, 0) > 0)
            {
                TranslateMessage(ref msg);
                DispatchMessage(ref msg);
            }
        }
        catch (Exception ex) { _log.Warn($"Power window thread failed: {ex.Message}"); }
    }

    private IntPtr WndProc(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam)
    {
        if (msg == 0x478 /* WM_POWERBROADCAST */)
        {
            uint code = (uint)wParam.ToInt32();
            if (IsSuspendBroadcast(code))
                Suspending?.Invoke($"WM_POWERBROADCAST PBT_APMSUSPEND (0x{code:X})");
            else if (IsResumeBroadcast(code))
                Resuming?.Invoke($"WM_POWERBROADCAST resume (0x{code:X})");
            else
                _log.Debug($"WM_POWERBROADCAST 0x{code:X} ignored.");
            return (IntPtr)1;
        }
        return DefWindowProc(hWnd, msg, wParam, lParam);
    }

    // ---- console control handlers (shutdown / logoff) ----
    private void RegisterConsoleHandlers()
    {
        try
        {
            SetConsoleCtrlHandler(ConsoleHandler, true);
            _log.Debug("Console control handler registered (CTRL_SHUTDOWN / CTRL_LOGOFF).");
        }
        catch (Exception ex) { _log.Warn($"SetConsoleCtrlHandler unavailable: {ex.Message}"); }
    }

    private static bool ConsoleHandler(uint ctrlType)
    {
        // CTRL_SHUTDOWN_EVENT=6, CTRL_LOGOFF_EVENT=5, CTRL_CLOSE_EVENT=2.
        // Fires on a console thread; keep it short. The supervisor's
        // KillServer is bounded by kill_timeout_seconds.
        if (ctrlType is 6 or 5 or 2)
            _instance?.ShuttingDown?.Invoke($"console ctrl event {ctrlType}");
        return true; // handled - let the shutdown proceed after we return
    }

    private static PowerMonitor? _instance;

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        if (ReferenceEquals(_instance, this)) _instance = null;
        try { SetConsoleCtrlHandler(ConsoleHandler, false); } catch { }
        if (_window != IntPtr.Zero)
        {
            try { PostQuitMessage(0); } catch { }
            try { _windowThread?.Join(TimeSpan.FromSeconds(2)); } catch { }
            try { DestroyWindow(_window); } catch { }
            _window = IntPtr.Zero;
        }
        try { _wmiWatcher?.Stop(); _wmiWatcher?.Dispose(); } catch { }
        _wmiWatcher = null;
    }

    // ---- Win32 interop ----
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct WNDCLASS
    {
        public uint style;
        public IntPtr lpfnWndProc;
        public int cbClsExtra, cbWndExtra;
        public IntPtr hInstance, hIcon, hCursor, hbrBackground;
        public string? lpszMenuName;
        public string lpszClassName;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MSG
    {
        public IntPtr hwnd; public uint message; public IntPtr wParam; public IntPtr lParam;
        public int time; public int pt_x, pt_y;
    }

    private delegate IntPtr WndProcDelegate(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, EntryPoint = "RegisterClassW")]
    private static extern ushort RegisterClass(ref WNDCLASS lpWndClass);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, EntryPoint = "CreateWindowExW")]
    private static extern IntPtr CreateWindowEx(uint dwExStyle, string lpClassName, string lpWindowName,
        uint dwStyle, int x, int y, int nWidth, int nHeight, IntPtr hWndParent, IntPtr hMenu,
        IntPtr hInstance, IntPtr lpParam);

    [DllImport("user32.dll")]
    private static extern int GetMessage(out MSG lpMsg, IntPtr hWnd, uint wMsgFilterMin, uint wMsgFilterMax);

    [DllImport("user32.dll")]
    private static extern bool TranslateMessage(ref MSG lpMsg);

    [DllImport("user32.dll")]
    private static extern IntPtr DispatchMessage(ref MSG lpMsg);

    [DllImport("user32.dll")]
    private static extern IntPtr DefWindowProc(IntPtr hWnd, uint Msg, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll")]
    private static extern bool DestroyWindow(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern bool PostQuitMessage(int nExitCode);

    [DllImport("kernel32.dll")]
    private static extern bool SetConsoleCtrlHandler(ConsoleCtrlHandlerDelegate handler, bool add);

    private delegate bool ConsoleCtrlHandlerDelegate(uint CtrlType);
}
