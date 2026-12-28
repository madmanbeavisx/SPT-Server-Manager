using Manager.Core.Server;

namespace Manager.Core.Mods;

/// <summary>SPT during one change: stopped for it, started again after it, and described for the user.</summary>
/// <param name="start">Start SPT after the change although it does not run now.</param>
internal sealed class ServerPause(IServerProcess server, bool start = false)
{
    private static readonly TimeSpan HealthLimit = TimeSpan.FromMinutes(3);

    private bool? _wasRunning = start ? true : null;
    private bool _stopFailed;
    private bool _rejectedBefore;

    /// <summary>Whether SPT ran when it was first stopped here, or is to run after the change.</summary>
    public bool WasRunning => _wasRunning ?? false;

    /// <summary>What SPT is doing now, from its actual state.</summary>
    public string Status => server.State switch
    {
        ServerState.Failed when _stopFailed => "SPT may still be running.",
        ServerState.Running => WasRunning ? "SPT is running again." : "SPT is running.",
        ServerState.Starting when Unhealthy => "SPT was started, but it does not answer. See the log.",
        ServerState.Starting => "SPT is starting.",
        ServerState.Stopping => "SPT is stopping.",
        ServerState.Failed => "SPT is not running. See the log.",
        _ => "SPT is stopped.",
    };

    private bool Unhealthy { get; set; }

    /// <summary>
    /// Whether SPT runs without mods since the change. If it did before too, the change is not to blame, and it may be
    /// one step of putting that right.
    /// </summary>
    public bool ModsRejected => !_rejectedBefore && server.ModsRejected;

    /// <summary>What SPT said about the mods it does not accept. Read it before the next start.</summary>
    public string? RejectionReason => server.RejectionReason;

    /// <summary>Files may only be changed after this returned true.</summary>
    public async Task<bool> StopAsync(CancellationToken ct)
    {
        if (_wasRunning is null)
        {
            _wasRunning = server.State is ServerState.Running or ServerState.Starting;
            _rejectedBefore = server.ModsRejected;
        }
        await server.StopAsync(ct);
        _stopFailed = server.State != ServerState.Stopped;
        return !_stopFailed;
    }

    /// <summary>Starts SPT if it ran before, and returns whether all is well.</summary>
    public async Task<bool> StartAgainAsync(CancellationToken ct)
    {
        if (!WasRunning) return true;
        ct.ThrowIfCancellationRequested();
        Unhealthy = false;
        await server.StartAsync(ct);
        Unhealthy = !await server.WaitUntilHealthyAsync(HealthLimit, ct);
        return !Unhealthy && !ModsRejected;
    }
}
