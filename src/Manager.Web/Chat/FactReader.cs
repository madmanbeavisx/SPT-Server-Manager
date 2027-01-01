using Manager.Core.Chat;
using Manager.Core.Headless;
using Manager.Core.Server;
using Manager.Web.News;
using Manager.Web.Restarts;

namespace Manager.Web.Chat;

/// <summary>Collects what the status message shows (Facade).</summary>
internal sealed class FactReader(
    IServerProcess spt, IStatusReader status, GameWatch watch, IRestarts restarts, HeadlessStore headless, HeadlessFleet fleet, TimeProvider time)
{
    public ServerFacts Read()
    {
        var versions = status.Read();
        return new ServerFacts(time.GetUtcNow(), spt.State, spt.RunningSince, versions.SptVersion, versions.FikaVersion,
            watch.Game?.Players, watch.Raids, Headless(), restarts.Next);
    }

    /// <summary>How many clients wait for a raid and how many have one, or null if there are none.</summary>
    public (int Free, int Busy)? Headless()
    {
        try
        {
            var states = headless.Load().Clients.Select(client => fleet.View(client.Id).State).ToList();
            return states.Count == 0 ? null : (states.Count(state => state == HeadlessState.Ready), states.Count(state => state == HeadlessState.InRaid));
        }
        catch (InvalidDataException)
        {
            return null; // The page tells that.
        }
    }
}
