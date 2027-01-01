using Manager.Core.Headless;
using Manager.Core.Mods;
using Manager.Core.Packs;
using Manager.Core.Server;

namespace Manager.Web;

/// <param name="Raid">The raid on a headless client that ends with SPT, or null.</param>
internal sealed record ManagerStatus(
    string State, DateTimeOffset? RunningSince, string SptVersion, string? FikaVersion, bool Busy, string? Step,
    string? LastError, string PanelPassword, string PackCode, bool ModsRejected, string? RejectionReason,
    string ManagerVersion, SptOffer? SptUpdate, long QueueRevision, string? Raid);

/// <summary>A newer SPT that the page can install.</summary>
internal sealed record SptOffer(string Version);

internal interface IStatusReader
{
    ManagerStatus Read();
}

/// <summary>Puts together what the page shows all the time (Facade).</summary>
internal sealed class StatusReader(
    IServerProcess server, OperationGate gate, ChangeRunner runner, IFikaSetup fika, SptSettings spt, IPlayerPack pack,
    ManagerSettings settings, UserText text, ModQueue queue, HeadlessFleet fleet) : IStatusReader
{
    private volatile Tuple<string?>? _fika;

    public ManagerStatus Read()
    {
        var operation = gate.Current is { IsChange: true } change ? change : null;
        var error = gate.LastError ?? server.StartError;
        try
        {
            // The list is left alone while a change works on it.
            if (operation is null || _fika is null) _fika = Tuple.Create(fika.InstalledVersion());
        }
        catch (InvalidDataException e)
        {
            _fika = Tuple.Create<string?>(null);
            error ??= text.Clean(e.Message);
        }
        return new ManagerStatus(
            server.State.ToString().ToLowerInvariant(), server.RunningSince, settings.SptVersion, _fika.Item1,
            operation is not null, operation is null ? null : runner.Step ?? operation.Step,
            error, spt.PanelStartPassword, pack.Code, server.ModsRejected,
            server.RejectionReason is { } reason ? text.Clean(reason) : null, PanelUpdates.Own.ToString(),
            settings.NewerSpt is { } newer ? new SptOffer(newer) : null, queue.Revision, fleet.RaidWarning());
    }
}
