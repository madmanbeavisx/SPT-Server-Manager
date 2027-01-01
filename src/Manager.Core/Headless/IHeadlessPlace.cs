using Manager.Core.Server;

namespace Manager.Core.Headless;

/// <summary>How a headless client runs in one kind of place (Strategy).</summary>
public interface IHeadlessPlace
{
    HeadlessPlaceKind Kind { get; }

    /// <summary>Why no client can run here, or null. The message is shown to the user.</summary>
    string? WhyNot { get; }

    /// <summary>Starts a client whose folder is ready. Throws if that does not work.</summary>
    /// <param name="spt">Where the client reaches SPT.</param>
    ILaunchedProcess Start(HeadlessClient client, Uri spt);

    /// <summary>The client if it still runs from before the panel ended, or null.</summary>
    ILaunchedProcess? FindLeftover(HeadlessClient client);

    /// <summary>Ends the client and everything it started. Returns when it is gone, and does nothing if it is not there.</summary>
    Task EndAsync(HeadlessClient client, CancellationToken ct);

    /// <summary>The last lines of what the client wrote.</summary>
    IReadOnlyList<string> Log(HeadlessClient client);
}
