using Manager.Core.Server;

namespace Manager.Core.Headless;

/// <summary>
/// All headless clients together (Facade): stops them, brings back those that ran, and asks Fika how they are.
/// </summary>
/// <param name="log">Takes trouble that nobody waits for.</param>
public sealed class HeadlessFleet(
    HeadlessStore store, HeadlessSupervisor supervisor, IFikaHeadless fika, TimeProvider time, Action<string> log) : IDisposable
{
    private static readonly TimeSpan AskEvery = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan HealthLimit = TimeSpan.FromMinutes(10);
    private static readonly TimeSpan NextAfter = TimeSpan.FromMinutes(2);

    private readonly CancellationTokenSource _end = new();
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly Lock _lock = new();
    private readonly HashSet<Guid> _wanted = []; // To be started with SPT the next time.
    private CancellationTokenSource _stopResume = new();
    private Task _resume = Task.CompletedTask;
    private bool _asking;
    private bool _takingTurns; // While clients are started one after another.

    public HeadlessView View(Guid id)
    {
        var view = supervisor.View(id);
        if (view.State != HeadlessState.Stopped) return view;
        lock (_lock) return _takingTurns && _wanted.Contains(id) ? new HeadlessView(HeadlessState.Queued) : view;
    }

    public bool IsRunning(Guid id) => supervisor.IsRunning(id);
    public bool IsActive(Guid id) => supervisor.Active.Contains(id);
    public bool AnyActive => supervisor.Active.Count > 0;
    public IReadOnlyList<string> Log(HeadlessClient client) => supervisor.Log(client);

    public Task StartAsync(HeadlessClient client, CancellationToken ct)
    {
        lock (_lock) _wanted.Remove(client.Id);
        KeepAsking();
        return supervisor.StartAsync(client, ct);
    }

    public Task StopAsync(Guid id, CancellationToken ct)
    {
        lock (_lock) _wanted.Remove(id);
        return supervisor.StopAsync(id, ct);
    }

    /// <summary>Stops all clients and remembers which ones ran. Never fails.</summary>
    public async Task StopAllAsync()
    {
        await _gate.WaitAsync();
        try
        {
            await _stopResume.CancelAsync();
            await _resume;
            var active = supervisor.Active;
            lock (_lock) _wanted.UnionWith(active);
            await Task.WhenAll(active.Select(id => supervisor.StopAsync(id, default)));
        }
        catch (Exception e)
        {
            log($"The headless clients could not be stopped: {e.Message}");
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>In the background: starts the clients that ran and those that start with SPT, once SPT is healthy and has its mods.</summary>
    public void Resume(IServerProcess spt)
    {
        lock (_lock)
        {
            _stopResume.Cancel();
            _stopResume = CancellationTokenSource.CreateLinkedTokenSource(_end.Token);
            _resume = ResumeAsync(spt, _resume, _stopResume.Token);
        }
    }

    /// <summary>Follows the clients that still run from before the panel ended. Call this once, before anything else.</summary>
    public void TakeOverLeftovers()
    {
        foreach (var client in Clients())
            try
            {
                if (supervisor.TakeOver(client)) KeepAsking();
            }
            catch (Exception e)
            {
                log($"The headless client {client.Settings.Name} could not be looked for: {e.Message}");
            }
    }

    /// <summary>Lets one client or all get the mods and settings of now, as soon as they have no raid.</summary>
    public void Renew(Guid? only = null) => supervisor.Renew(only);

    /// <summary>What the user must know before SPT or the given client is stopped, or null.</summary>
    public string? RaidWarning(Guid? only = null)
    {
        var raids = Clients().Where(client => only is null || client.Id == only)
            .Select(client => (client.Settings.Name, View: supervisor.View(client.Id))).Where(client => client.View.State == HeadlessState.InRaid)
            .Select(client => "A raid " + client.View.Players switch { 0 => "", 1 => "with 1 player ", var players => $"with {players} players " }
                + $"is running on {client.Name}. It ends.").ToList();
        return raids.Count == 0 ? null : string.Join(' ', raids);
    }

    public void Dispose() => _end.Cancel();

    private async Task ResumeAsync(IServerProcess spt, Task before, CancellationToken ct)
    {
        try
        {
            await Task.Yield();
            await before;
            lock (_lock) _wanted.UnionWith(Clients().Where(client => client.Settings.StartWithSpt).Select(client => client.Id));
            if (!await spt.WaitUntilHealthyAsync(HealthLimit, ct) || spt.ModsRejected) return;
            lock (_lock) _takingTurns = true;
            foreach (var client in Clients())
            {
                lock (_lock) if (!_wanted.Contains(client.Id)) continue;
                ct.ThrowIfCancellationRequested();
                await StartAsync(client, ct);
                // Loading the game is the most work, so they do not all do it at once.
                for (var end = time.GetUtcNow() + NextAfter; supervisor.View(client.Id).State == HeadlessState.Starting && time.GetUtcNow() < end;)
                    await Task.Delay(TimeSpan.FromSeconds(1), time, ct);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // SPT stops again. Those that were not started yet are still wanted.
        }
        catch (Exception e)
        {
            log($"The headless clients could not be started: {e.Message}");
        }
        finally
        {
            lock (_lock) _takingTurns = false;
        }
    }

    private void KeepAsking()
    {
        lock (_lock)
        {
            if (_asking) return;
            _asking = true;
            _ = AskAsync(_end.Token);
        }
    }

    private async Task AskAsync(CancellationToken ct)
    {
        try
        {
            while (true)
            {
                await Task.Delay(AskEvery, time, ct);
                if (supervisor.Active.Count > 0 && await fika.ConnectedAsync(ct) is { } connected) supervisor.Report(connected);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // The panel closes.
        }
        catch (Exception e)
        {
            lock (_lock) _asking = false; // The next start tries again.
            log($"Fika could not be asked about the headless clients: {e.Message}");
        }
    }

    private IReadOnlyList<HeadlessClient> Clients()
    {
        try
        {
            return store.Load().Clients;
        }
        catch (InvalidDataException e)
        {
            log(e.Message);
            return [];
        }
    }
}
