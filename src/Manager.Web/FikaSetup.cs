using Manager.Core.Forge;
using Manager.Core.Mods;
using Manager.Core.Server;

namespace Manager.Web;

internal interface IFikaSetup
{
    /// <summary>Fika's version, or null unless both of its mods are installed at the same one.</summary>
    string? InstalledVersion();

    /// <summary>
    /// Installs what is missing of Fika, then starts SPT. Trouble that leaves Fika complete, such as with the player
    /// pack, does not keep SPT stopped, but is still thrown.
    /// </summary>
    Task InstallAndStartAsync(CancellationToken ct);

    /// <summary>Whether Fika is complete, but older than the version it should have.</summary>
    bool IsBehind { get; }

    /// <summary>
    /// Updates Fika and starts SPT with it. If that does not work, SPT is started with the previous Fika, and what went
    /// wrong is thrown.
    /// </summary>
    Task MatchAndStartAsync(CancellationToken ct);
}

internal sealed class FikaSetup(
    IModStore store, ModPlanner planner, ChangeRunner runner, IServerProcess server, ManagerSettings settings) : IFikaSetup
{
    public string? InstalledVersion()
    {
        var parts = store.Load().Where(m => FikaMods.Contains(m.ModId)).OrderByDescending(m => m.ModId == FikaMods.Server).ToList();
        return parts.Count == 2 && ModVersionOrder.Same(parts[0].Version, parts[1].Version) ? parts[0].Version : null;
    }

    public async Task InstallAndStartAsync(CancellationToken ct)
    {
        var plan = await planner.FikaAsync(settings.FikaVersion, ct);
        try
        {
            await runner.ApplyAsync(plan, ct);
        }
        catch (ChangeFailedException e) when (!runner.UndoUnfinished && InstalledVersion() is not null)
        {
            await server.StartAsync(ct);
            throw new ChangeFailedException($"{e.Message} Fika itself is installed, so SPT is started anyway.", e);
        }
        await server.StartAsync(ct);
    }

    // Never down: the user may have taken a newer one, and an older one may not read what that wrote.
    // And not before SPT, because the newer Fika may be for the newer SPT only.
    public bool IsBehind => settings.NewerSpt is null && InstalledVersion() is { } version && ModVersionOrder.Instance.Compare(version, settings.FikaVersion) < 0;

    public async Task MatchAndStartAsync(CancellationToken ct)
    {
        try
        {
            await runner.ApplyAsync(await planner.FikaAsync(settings.FikaVersion, ct), ct, start: true);
        }
        catch (Exception e) when (!ct.IsCancellationRequested && !runner.UndoUnfinished && server.State == ServerState.Stopped)
        {
            await server.StartAsync(ct);
            throw new ChangeFailedException(
                $"Fika could not be updated to {settings.FikaVersion}, so SPT is started with Fika {InstalledVersion()}. {e.Message}", e);
        }
    }
}
