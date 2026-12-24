namespace DisplacerLlama;

/// <summary>Thread-safe log: ring buffer for the UI, append-only file, optional console echo.</summary>
public sealed class AppLog
{
    private readonly object _lock = new();
    private readonly Queue<string> _lines = new();
    private readonly int _maxLines;
    private readonly string _filePath;
    private readonly bool _toConsole;

    public event Action? Changed;

    public AppLog(string filePath, int maxLines = 500, bool toConsole = false)
    {
        _filePath = filePath;
        _maxLines = Math.Max(50, maxLines);
        _toConsole = toConsole;
    }

    public void Info(string msg) => Write("INFO", msg);
    public void Warn(string msg) => Write("WARN", msg);
    public void Error(string msg) => Write("ERROR", msg);
    public void Debug(string msg) => Write("DEBUG", msg);

    private void Write(string level, string msg)
    {
        var line = $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss}] [{level}] {msg}";
        lock (_lock)
        {
            _lines.Enqueue(line);
            while (_lines.Count > _maxLines) _lines.Dequeue();
        }
        try { File.AppendAllText(_filePath, line + Environment.NewLine); }
        catch { /* log file is best-effort; never crash the watcher over it */ }
        if (_toConsole) Console.WriteLine(line);
        Changed?.Invoke();
    }

    public string GetText()
    {
        lock (_lock) return string.Join(Environment.NewLine, _lines);
    }
}
