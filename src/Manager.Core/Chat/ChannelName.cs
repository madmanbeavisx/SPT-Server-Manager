namespace Manager.Core.Chat;

/// <summary>
/// Decides what the status channel is called. Discord lets a channel be renamed twice in ten minutes, so a short
/// restart does not count, and a name that had to wait is the newest one when it comes.
/// </summary>
public sealed class ChannelName
{
    public const string Up = "🟢server-status", Down = "🔴server-status";

    private static readonly TimeSpan DownAfter = TimeSpan.FromMinutes(2);
    private static readonly TimeSpan Window = TimeSpan.FromMinutes(10);
    private const int MostInWindow = 2;

    private readonly Queue<DateTimeOffset> _renamed = new();
    private DateTimeOffset? _downSince;
    private DateTimeOffset _notBefore;

    /// <summary>The name to give now, or null to leave it.</summary>
    /// <param name="closing">Whether the panel closes, so that there is no later.</param>
    public string? Next(string current, bool isUp, DateTimeOffset now, bool closing = false)
    {
        _downSince = isUp ? null : _downSince ?? now;
        var wanted = isUp ? Up : closing || now - _downSince >= DownAfter ? Down : null;
        if (wanted is null || wanted == current || now < _notBefore) return null;
        while (_renamed.TryPeek(out var first) && now - first >= Window) _renamed.Dequeue();
        return _renamed.Count < MostInWindow ? wanted : null;
    }

    public void Renamed(DateTimeOffset now) => _renamed.Enqueue(now);

    /// <summary>Discord did not take it, so it is left alone for a while.</summary>
    public void Refused(DateTimeOffset now) => _notBefore = now + Window;
}
