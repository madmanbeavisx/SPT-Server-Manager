using System.Collections.Concurrent;
using Manager.Core.Server;

namespace Manager.Core.Headless;

public enum HeadlessState
{
    Stopped,

    /// <summary>SPT runs, and others are started first.</summary>
    Queued,
    Starting,

    /// <summary>Connected, and waiting for players.</summary>
    Ready,
    InRaid,

    /// <summary>It runs but never reached SPT, also after another try. It was stopped.</summary>
    Stuck,

    /// <summary>It could not be started, or kept ending.</summary>
    GivenUp,
}

/// <param name="Players">How many play in its raid.</param>
/// <param name="Reason">What went wrong, or null.</param>
/// <param name="Since">When this state began, or null if it never ran.</param>
public sealed record HeadlessView(HeadlessState State, int Players = 0, string? Reason = null, DateTimeOffset? Since = null);

/// <summary>
/// Keeps headless clients running. A client ends after a raid, so an end is normal, and it is started again. Each client
/// has a loop of its own, which alone starts and ends it (State).
/// </summary>
/// <param name="prepare">Gets a client ready to start, and returns it with its settings of now.</param>
/// <param name="spt">Where clients reach SPT.</param>
public sealed class HeadlessSupervisor(
    IReadOnlyList<IHeadlessPlace> places, Func<Guid, CancellationToken, Task<HeadlessClient>> prepare, Uri spt, TimeProvider time)
{
    private const int MostQuickEnds = 5;
    private static readonly TimeSpan QuickEnd = TimeSpan.FromMinutes(1);
    private static readonly TimeSpan Pause = TimeSpan.FromSeconds(3);
    private static readonly TimeSpan StuckAfter = TimeSpan.FromMinutes(5);

    /// <summary>No client connects this soon, so what Fika says is still about the run before.</summary>
    private static readonly TimeSpan TooSoon = TimeSpan.FromSeconds(15);

    private readonly ConcurrentDictionary<Guid, Entry> _entries = new();

    /// <summary>Returns at once. Does nothing if the client runs already.</summary>
    public async Task StartAsync(HeadlessClient client, CancellationToken ct)
    {
        var entry = _entries.GetOrAdd(client.Id, _ => new Entry());
        await entry.Gate.WaitAsync(ct);
        try
        {
            if (entry.Loop.IsCompleted) Begin(entry, client, null);
        }
        finally
        {
            entry.Gate.Release();
        }
    }

    /// <summary>Follows a client that still runs from before. Returns false if there is none.</summary>
    public bool TakeOver(HeadlessClient client)
    {
        var entry = _entries.GetOrAdd(client.Id, _ => new Entry());
        if (!entry.Loop.IsCompleted || PlaceOf(client).FindLeftover(client) is not { } process) return false;
        Begin(entry, client, process);
        return true;
    }

    /// <summary>Returns when the client has ended.</summary>
    public async Task StopAsync(Guid id, CancellationToken ct)
    {
        if (!_entries.TryGetValue(id, out var entry)) return;
        await entry.Gate.WaitAsync(ct);
        try
        {
            await entry.Stop.CancelAsync();
            await entry.Loop;
            if (entry.View.State != HeadlessState.Stopped) Set(entry, HeadlessState.Stopped);
        }
        finally
        {
            entry.Gate.Release();
        }
    }

    public HeadlessView View(Guid id) => _entries.TryGetValue(id, out var entry) ? entry.View : new HeadlessView(HeadlessState.Stopped);

    /// <summary>The clients that run or are being started, also between two raids.</summary>
    public IReadOnlyList<Guid> Active => _entries.Where(entry => !entry.Value.Loop.IsCompleted).Select(entry => entry.Key).ToList();

    /// <summary>Lets every running client be started again with the mods and settings of now, once it waits for players.</summary>
    /// <param name="only">One client, or null for all.</param>
    public void Renew(Guid? only = null)
    {
        foreach (var (id, entry) in _entries) if (only is null || id == only) entry.IsOld = true;
    }

    /// <summary>Whether its program is there.</summary>
    public bool IsRunning(Guid id) => _entries.TryGetValue(id, out var entry) && entry.Process is { Exited.IsCompleted: false };

    public IReadOnlyList<string> Log(HeadlessClient client) => PlaceOf(client).Log(client);

    /// <summary>Takes what Fika says. Without an answer from Fika this must not be called, as nothing is known then.</summary>
    /// <param name="connected">The profiles of all connected clients with Fika's number of players, which counts the host.</param>
    public void Report(IReadOnlyDictionary<string, int> connected)
    {
        foreach (var entry in _entries.Values)
            lock (entry)
            {
                if (entry.Process is not { Exited.IsCompleted: false } || entry.Client?.ProfileId is not { } profile) continue;
                var now = time.GetUtcNow();
                if (now < entry.BelievedFrom) continue;
                if (connected.TryGetValue(profile, out var players))
                {
                    entry.WasStuck = false;
                    Change(entry, players > 0 ? HeadlessState.InRaid : HeadlessState.Ready, Math.Max(0, players - 1));
                    if (players == 0 && entry.IsOld) entry.EndNow.TrySetResult(Ending.Renewed);
                }
                // In a raid it may be busy. Ending it would cost the players their raid.
                else if (entry.View.State == HeadlessState.Ready) Change(entry, HeadlessState.Starting, 0);
                else if (entry.View.State == HeadlessState.Starting && now - entry.View.Since >= StuckAfter) entry.EndNow.TrySetResult(Ending.Stuck);
            }
    }

    private void Begin(Entry entry, HeadlessClient client, ILaunchedProcess? leftover)
    {
        entry.Stop = new CancellationTokenSource();
        entry.WasStuck = false;
        Set(entry, HeadlessState.Starting);
        entry.Loop = Task.Run(() => KeepAsync(entry, client, leftover, entry.Stop.Token));
    }

    /// <summary>Starts a client again and again until it is stopped or there is no point. Never fails.</summary>
    private async Task KeepAsync(Entry entry, HeadlessClient client, ILaunchedProcess? leftover, CancellationToken stop)
    {
        var quickEnds = 0;
        try
        {
            while (true)
            {
                var process = leftover;
                if (process is null)
                {
                    Set(entry, HeadlessState.Starting);
                    entry.IsOld = false; // Before the mods are read.
                    client = await prepare(client.Id, stop);
                    var place = PlaceOf(client);
                    if (place.WhyNot is { } whyNot) throw new HeadlessRefusedException(whyNot);
                    stop.ThrowIfCancellationRequested();
                    process = place.Start(client, spt);
                }
                var (started, endNow) = (time.GetUtcNow(), new TaskCompletionSource<Ending>(TaskCreationOptions.RunContinuationsAsynchronously));
                lock (entry)
                {
                    (entry.Client, entry.Process, entry.EndNow) = (client, process, endNow);
                    entry.BelievedFrom = leftover is null ? started + TooSoon : started;
                    entry.View = new HeadlessView(HeadlessState.Starting, Since: started);
                }
                leftover = null;

                if (await Task.WhenAny(process.Exited, endNow.Task).WaitAsync(stop) == endNow.Task)
                {
                    await PlaceOf(client).EndAsync(client, default);
                    var isStuck = await endNow.Task == Ending.Stuck;
                    if (isStuck && entry.WasStuck)
                    {
                        Set(entry, HeadlessState.Stuck, "It did not connect to SPT within 5 minutes, also after another try. " + LastLines(client));
                        return;
                    }
                    entry.WasStuck = isStuck;
                }
                else if ((quickEnds = time.GetUtcNow() - started < QuickEnd ? quickEnds + 1 : 0) == MostQuickEnds)
                {
                    Set(entry, HeadlessState.GivenUp, $"It ended {MostQuickEnds} times within a minute after its start. " + LastLines(client));
                    return;
                }
                Set(entry, HeadlessState.Starting);
                await Task.Delay(Pause, time, stop);
            }
        }
        catch (Exception e)
        {
            var stopped = stop.IsCancellationRequested;
            if (await EndAsync(client) is { } trouble) Set(entry, HeadlessState.GivenUp, trouble);
            else if (stopped) Set(entry, HeadlessState.Stopped);
            else Set(entry, HeadlessState.GivenUp, e.Message);
        }
    }

    /// <summary>Returns what went wrong, or null.</summary>
    private async Task<string?> EndAsync(HeadlessClient client)
    {
        try
        {
            using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(20));
            await PlaceOf(client).EndAsync(client, limit.Token);
            return null;
        }
        catch (Exception e)
        {
            return "It could not be ended: " + e.Message;
        }
    }

    private string LastLines(HeadlessClient client) => "The last lines of its log:\n" + string.Join('\n', PlaceOf(client).Log(client).TakeLast(10));

    private IHeadlessPlace PlaceOf(HeadlessClient client) => places.FirstOrDefault(place => place.Kind == client.Settings.Place)
        ?? throw new HeadlessRefusedException("This panel cannot run this kind of headless client yet.");

    private void Set(Entry entry, HeadlessState state, string? reason = null)
    {
        lock (entry) entry.View = new HeadlessView(state, Reason: reason, Since: time.GetUtcNow());
    }

    private void Change(Entry entry, HeadlessState state, int players)
    {
        if (entry.View.State != state) entry.View = new HeadlessView(state, players, Since: time.GetUtcNow());
        else if (entry.View.Players != players) entry.View = entry.View with { Players = players };
    }

    /// <summary>Why a client is ended that is to be started again.</summary>
    private enum Ending { Stuck, Renewed }

    /// <summary>What is known about a client. The view and the process are changed under its lock.</summary>
    private sealed class Entry
    {
        public SemaphoreSlim Gate { get; } = new(1, 1);
        public CancellationTokenSource Stop { get; set; } = new();
        public Task Loop { get; set; } = Task.CompletedTask;
        public volatile HeadlessView View = new(HeadlessState.Stopped);
        public HeadlessClient? Client { get; set; }
        public ILaunchedProcess? Process { get; set; }
        public TaskCompletionSource<Ending> EndNow { get; set; } = new();
        public DateTimeOffset BelievedFrom { get; set; }
        public volatile bool WasStuck;
        public volatile bool IsOld;
    }
}
