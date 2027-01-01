using Manager.Core.Server;

namespace Manager.Core.Headless;

/// <summary>
/// Adds the headless clients to SPT (Decorator), so that whatever stops or starts SPT does so with them too: the
/// buttons, mod changes, updates and the end of the panel.
/// </summary>
public sealed class ServerWithHeadless(IServerProcess spt, HeadlessFleet fleet) : IServerProcess
{
    public ServerState State => spt.State;
    public DateTimeOffset? RunningSince => spt.RunningSince;
    public bool ModsRejected => spt.ModsRejected;
    public string? RejectionReason => spt.RejectionReason;
    public string? StartError => spt.StartError;
    public IReadOnlyList<string> Log => spt.Log;

    public bool TakeOverLeftover()
    {
        fleet.TakeOverLeftovers();
        return spt.TakeOverLeftover();
    }

    public async Task StartAsync(CancellationToken ct)
    {
        var before = spt.State;
        // Clients that are left over from before the panel ended. Their mods may be changed by now.
        if (before == ServerState.Stopped) await fleet.StopAllAsync();
        await spt.StartAsync(ct);
        if (before is not (ServerState.Starting or ServerState.Running) && spt.State is ServerState.Starting or ServerState.Running) fleet.Resume(spt);
    }

    public async Task StopAsync(CancellationToken ct)
    {
        await fleet.StopAllAsync();
        await spt.StopAsync(ct);
    }

    public Task<bool> WaitUntilHealthyAsync(TimeSpan limit, CancellationToken ct) => spt.WaitUntilHealthyAsync(limit, ct);
}
