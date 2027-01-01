using Manager.Core;
using Manager.Core.Chat;
using Manager.Core.Server;

namespace Manager.Web.Chat;

internal enum WaitKind { Server, Headless }

/// <summary>Someone who wants to be pinged once.</summary>
internal sealed record Wait(ulong User, ulong Channel, WaitKind For, DateTimeOffset Since);

internal sealed record WaitFile(IReadOnlyList<Wait> Waits)
{
    public static readonly WaitFile None = new([]);
}

/// <summary>Keeps who waits for what, also while the panel does not run (Repository).</summary>
internal sealed class WaitList
{
    private const int Most = 200;

    private readonly JsonFile<WaitFile> _file;
    private readonly Lock _lock = new();
    private volatile IReadOnlyList<Wait> _waits = [];

    public WaitList(ManagerPaths paths, ILogger<WaitList> log)
    {
        _file = new JsonFile<WaitFile>(Path.Combine(paths.DataDir, "discord-waits.json"), "The list of who waits for a ping", WaitFile.None);
        try
        {
            _waits = _file.Load().Waits;
        }
        catch (InvalidDataException e)
        {
            log.LogError(e, "Nobody who waited for a ping gets one."); // The panel works without.
        }
    }

    public IReadOnlyList<Wait> All => _waits;

    /// <summary>Adds one, in place of the same person's earlier wait for the same.</summary>
    public void Add(Wait wait) => Change(waits =>
    {
        var others = waits.Where(other => !IsSame(other, wait)).ToList();
        return others.Count < Most ? [.. others, wait] : throw RefusedException.Conflict("Too many people are waiting already. Try again later.");
    });

    /// <summary>Takes out those that <paramref name="wanted"/> is true for, and returns them.</summary>
    public IReadOnlyList<Wait> Take(Func<Wait, bool> wanted)
    {
        IReadOnlyList<Wait> taken = [];
        Change(waits =>
        {
            taken = waits.Where(wanted).ToList();
            return taken.Count == 0 ? waits : waits.Except(taken).ToList();
        });
        return taken;
    }

    /// <summary>Puts back what was taken out for nothing, except where the person has asked again since.</summary>
    public void PutBack(IReadOnlyList<Wait> taken) => Change(waits => [.. taken.Where(wait => !waits.Any(other => IsSame(other, wait))), .. waits]);

    private static bool IsSame(Wait one, Wait other) => (one.User, one.For) == (other.User, other.For);

    private void Change(Func<IReadOnlyList<Wait>, IReadOnlyList<Wait>> change)
    {
        lock (_lock)
        {
            var waits = change(_waits);
            if (ReferenceEquals(waits, _waits)) return;
            _file.Save(new WaitFile(waits)); // First, so that nobody is pinged again and again if this fails.
            _waits = waits;
        }
    }
}

/// <summary>Knows whether what people wait for is there.</summary>
internal sealed class Readiness(IServerProcess spt, FactReader facts)
{
    /// <summary>Null if it never will be, as there are no headless clients.</summary>
    public bool? Of(WaitKind kind) => kind switch
    {
        WaitKind.Server => spt.State == ServerState.Running,
        _ => facts.Headless() is { } headless ? headless.Free > 0 : null,
    };
}

/// <summary>Pings everyone once who waits for something that is there now.</summary>
internal sealed class PingService(WaitList waits, Readiness readiness, IChatPlatform platform, BotStore store, TimeProvider time, ILogger<PingService> log)
{
    private const int MostAtOnce = 50; // So that the mentions fit into one message.
    private static readonly TimeSpan TooOld = TimeSpan.FromDays(7);
    private static readonly TimeSpan TryAgain = TimeSpan.FromMinutes(1);

    private DateTimeOffset _next;

    /// <summary>Call it every few seconds, and only once at a time.</summary>
    public async Task TickAsync(CancellationToken ct)
    {
        var now = time.GetUtcNow();
        if (waits.All.Count == 0 || now < _next) return;
        waits.Take(wait => now - wait.Since >= TooOld);
        if (platform.State != ChatState.Connected || platform.Servers.All(server => server.Id != store.Settings.Server)) return;
        foreach (var kind in Enum.GetValues<WaitKind>())
            if (waits.All.Any(wait => wait.For == kind) && readiness.Of(kind) == true)
                foreach (var channel in waits.Take(wait => wait.For == kind).GroupBy(wait => wait.Channel))
                    foreach (var some in channel.Chunk(MostAtOnce))
                        await PingAsync(channel.Key, kind, some, ct);
    }

    private async Task PingAsync(ulong channel, WaitKind kind, IReadOnlyList<Wait> some, CancellationToken ct)
    {
        try
        {
            await platform.PingAsync(channel, some.Select(wait => wait.User).ToList(),
                new ChatMessage(kind == WaitKind.Server ? "🟢 The server is up" : "🟢 A headless client is free", null, ChatColor.Green), ct);
        }
        catch (ChatException e) when (e.Trouble is ChatTrouble.Gone or ChatTrouble.NotAllowed)
        {
            log.LogWarning("Discord: people who waited could not be pinged. {Reason}", e.Message);
        }
        catch (Exception e)
        {
            waits.PutBack(some);
            _next = time.GetUtcNow() + TryAgain;
            if (e is not ChatException) throw;
        }
    }
}
