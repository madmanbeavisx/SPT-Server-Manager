using Manager.Core.Mods;

namespace Manager.Core.Headless;

/// <summary>Everything that is done before a client starts, in order (Facade).</summary>
/// <param name="address">SPT's address as it was chosen, or null.</param>
public sealed class HeadlessPreparer(
    HeadlessStore store, GameCopies copies, IModStore mods, HeadlessPlugin plugin, ClientPreparation files, SptReach reach, string? address)
{
    /// <summary>Returns the client with its settings of now, or throws a <see cref="HeadlessRefusedException"/>.</summary>
    public async Task<HeadlessClient> GetReadyAsync(Guid id, CancellationToken ct)
    {
        var list = store.Load();
        var client = list.Clients.FirstOrDefault(client => client.Id == id) ?? throw new HeadlessRefusedException("This headless client was removed.");
        var copy = copies.Ready();
        if (await reach.CheckAsync(address, ct) is { } trouble) throw new HeadlessRefusedException(trouble);
        var pluginFile = await plugin.EnsureAsync(ct);
        ct.ThrowIfCancellationRequested();

        var folder = new ClientFolder(copy, id);
        folder.Build();
        files.Prepare(client, folder, mods.Load(), list.SkipMods, pluginFile);
        return client;
    }
}

/// <summary>Lets the headless clients get changed client mods and settings (Observer).</summary>
public sealed class HeadlessRenewal(HeadlessFleet fleet) : IModsChanged
{
    public void ModsChanged(IReadOnlyList<InstalledMod> mods) => fleet.Renew();
}
