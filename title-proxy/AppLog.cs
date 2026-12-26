namespace TitleProxy;

/// <summary>Small thread-safe file/console logger for the proxy and child process output.</summary>
public sealed class AppLog
{
    private readonly string _path;
    private readonly object _sync = new();

    public AppLog(string path)
    {
        _path = path;
        var directory = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(directory)) Directory.CreateDirectory(directory);
    }

    public void Info(string message) => Write("INFO", message);

    public void Error(string message) => Write("ERROR", message);

    private void Write(string level, string message)
    {
        var line = $"{DateTimeOffset.Now:yyyy-MM-dd HH:mm:ss.fff} {level} {message}{Environment.NewLine}";
        lock (_sync)
        {
            File.AppendAllText(_path, line);
            Console.Write(line);
        }
    }
}
