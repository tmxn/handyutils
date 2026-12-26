namespace TitleProxy;

public sealed record RequestHistoryEntry(
    DateTimeOffset Timestamp,
    string Model,
    bool Stream,
    int Messages,
    string Backend,
    int Status,
    long Bytes,
    double ElapsedMs,
    string? Error);

/// <summary>Thread-safe bounded history used for /health diagnostics. Independent of file logging.</summary>
public sealed class RequestHistory
{
    private readonly object _sync = new();
    private readonly List<RequestHistoryEntry> _entries = new();

    public void Record(RequestHistoryEntry entry)
    {
        lock (_sync)
        {
            _entries.Add(entry);
            if (_entries.Count > 10) _entries.RemoveRange(0, _entries.Count - 10);
        }
    }

    public IReadOnlyList<RequestHistoryEntry> Recent()
    {
        lock (_sync)
        {
            return _entries.TakeLast(10).Reverse().ToList();
        }
    }
}
