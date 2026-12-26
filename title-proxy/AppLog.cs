namespace TitleProxy;

/// <summary>Small thread-safe file logger for the proxy and child process output.</summary>
public sealed class AppLog
{
    private readonly string _path;
    private readonly bool _enabled;
    private readonly object _sync = new();

    public AppLog(string path, bool enabled = true)
    {
        _path = path;
        _enabled = enabled;
        if (_enabled)
        {
            var directory = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(directory)) Directory.CreateDirectory(directory);
        }
    }

    public bool Enabled => _enabled;

    public void Info(string message) => Write("INFO", message);

    public void Error(string message) => Write("ERROR", message);

    private void Write(string level, string message)
    {
        if (!_enabled) return;
        var line = $"{DateTimeOffset.Now:yyyy-MM-dd HH:mm:ss.fff} {level} {message}{Environment.NewLine}";
        lock (_sync)
        {
            File.AppendAllText(_path, line);
        }
    }
}
