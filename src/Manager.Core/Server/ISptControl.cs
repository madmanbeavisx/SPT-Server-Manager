namespace Manager.Core.Server;

/// <summary>How SPT is started and ended on this system (Strategy).</summary>
public interface ISptControl
{
    /// <summary>Throws if SPT cannot be started.</summary>
    ILaunchedProcess Start();

    /// <summary>An SPT that still runs from an earlier run of the manager, or null. The next stop is then for that one.</summary>
    ILaunchedProcess? FindLeftover() => null;

    /// <summary>
    /// Asks SPT to close. Returns when it was asked, not when it has ended. Never fails: trouble is only logged,
    /// because whether SPT ended is what counts. <paramref name="giveUp"/> ends the asking.
    /// </summary>
    Task AskToStopAsync(CancellationToken giveUp);

    /// <summary>Ends SPT and what it started, without asking. Otherwise like <see cref="AskToStopAsync"/>.</summary>
    Task KillAsync(CancellationToken giveUp);
}
