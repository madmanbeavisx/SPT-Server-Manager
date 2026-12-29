namespace Manager.Core.Forge;

/// <summary>
/// Keeps the manager within what the Forge allows one address: 100 requests a minute, or it is blocked for an hour,
/// and 2500 a day, or it is banned. Other programs may use the same address, so the manager stays below that.
/// </summary>
internal sealed class ForgeBudget(TimeProvider time)
{
    private const int MostForExtras = 60;
    private const int Most = 90;
    private static readonly TimeSpan Window = TimeSpan.FromMinutes(1);

    private readonly Lock _lock = new();
    private readonly Queue<DateTimeOffset> _sent = new();
    private DateTimeOffset _blockedUntil;

    /// <summary>Counts a request, and waits first if there were too many. Throws while the Forge blocks this address.</summary>
    /// <param name="extra">For what the manager can do without: refused instead of waiting, and earlier.</param>
    public async Task SpendAsync(bool extra, CancellationToken ct)
    {
        while (true)
        {
            TimeSpan wait;
            lock (_lock)
            {
                var now = time.GetUtcNow();
                ThrowIfBlocked(now);
                while (_sent.TryPeek(out var oldest) && now - oldest >= Window) _sent.Dequeue();
                if (_sent.Count < (extra ? MostForExtras : Most))
                {
                    _sent.Enqueue(now);
                    return;
                }
                wait = _sent.Peek() + Window - now;
            }
            if (extra) throw new ForgeUnavailableException("Too much was asked of the Forge in the last minute.");
            await Task.Delay(wait, time, ct);
        }
    }

    /// <summary>Nothing is asked for this long. A longer block that is known already stays.</summary>
    public void Block(TimeSpan length)
    {
        lock (_lock)
        {
            var until = time.GetUtcNow() + length;
            if (until > _blockedUntil) _blockedUntil = until;
        }
    }

    public void ThrowIfBlocked()
    {
        lock (_lock) ThrowIfBlocked(time.GetUtcNow());
    }

    private void ThrowIfBlocked(DateTimeOffset now)
    {
        if (now < _blockedUntil)
            throw new ForgeUnavailableException(
                $"The Forge does not answer this address for now, because it got too many requests. The manager asks again in {InWords(_blockedUntil - now)}.");
    }

    private static string InWords(TimeSpan wait)
    {
        var minutes = (int)Math.Ceiling(wait.TotalMinutes);
        var (count, unit) = minutes < 60 ? (minutes, "minute") : ((int)Math.Round(minutes / 60.0), "hour");
        return $"{count} {unit}{(count == 1 ? "" : "s")}";
    }
}
