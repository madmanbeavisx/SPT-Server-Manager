namespace Manager.Core.Server;

public enum ServerState { Stopped, Starting, Running, Stopping, Failed }

/// <summary>The SPT server as the manager sees it.</summary>
public interface IServerProcess
{
    ServerState State { get; }
    DateTimeOffset? RunningSince { get; }

    /// <summary>
    /// Whether SPT found a mod it does not accept. It then runs without any mod, and otherwise looks healthy.
    /// </summary>
    bool ModsRejected { get; }

    /// <summary>What SPT said about the mods it did not accept, or null. Kept apart from <see cref="Log"/>, which only has the last lines.</summary>
    string? RejectionReason { get; }

    /// <summary>What kept SPT from being started the last time, or null.</summary>
    string? StartError { get; }

    /// <summary>
    /// Whether an SPT still runs from before the manager was started. It then counts as failed until it is stopped.
    /// Call this once, before anything else.
    /// </summary>
    bool TakeOverLeftover();

    /// <summary>
    /// Starts SPT and returns without waiting for it to be healthy. Does nothing if SPT is already there.
    /// A failure is reported by <see cref="State"/> and <see cref="Log"/>, not thrown.
    /// </summary>
    Task StartAsync(CancellationToken ct);

    /// <summary>
    /// Stops SPT and returns when it has ended. Afterwards <see cref="State"/> is Stopped, or Failed if SPT
    /// could not be stopped and is still there. The token only cancels waiting for an earlier start or stop.
    /// </summary>
    Task StopAsync(CancellationToken ct);

    /// <summary>True once SPT answers; false when it has ended or the limit has passed.</summary>
    Task<bool> WaitUntilHealthyAsync(TimeSpan limit, CancellationToken ct);

    IReadOnlyList<string> Log { get; }
}

/// <summary>Settings that are put in place before SPT starts and read back after it ends.</summary>
public interface IServerSettings
{
    /// <summary>Throws if SPT must not be started.</summary>
    void Apply();

    void Capture();
}
