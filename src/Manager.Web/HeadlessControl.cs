using System.Net.NetworkInformation;
using Manager.Core.Headless;
using Manager.Core.Host;
using Manager.Core.Mods;
using Manager.Core.NarcoNet;
using Manager.Core.Server;

namespace Manager.Web;

internal sealed record HeadlessClientView(Guid Id, HeadlessSettings Settings, HeadlessView View, string? Raid);

internal sealed record HeadlessModView(int Id, string Name, bool Skipped);

/// <param name="WhyNot">Why this panel cannot have headless clients, or null.</param>
/// <param name="Mods">The client mods that can be left out, or null if NarcoNet's settings say that.</param>
/// <param name="Wide">Null if Fika's settings cannot be read.</param>
internal sealed record HeadlessPage(
    string? WhyNot, string? Folder, string? GameFolder, CopyView Copy, string? Address, int NextPort, long? FreeMemory,
    FikaWide? Wide, IReadOnlyList<HeadlessModView>? Mods, IReadOnlyList<HeadlessClientView> Clients);

/// <summary>What the page can do with headless clients. What changes something returns once it is done or begun.</summary>
internal interface IHeadlessControl
{
    HeadlessPage Read();

    /// <summary>Begins to copy the game, or brings the copy up to date.</summary>
    void SetGame(string gameFolder, string folder);

    /// <summary>Makes a client and starts it if SPT runs.</summary>
    Task CreateAsync(HeadlessSettings settings);

    /// <summary>A running client gets its new settings once it has no raid.</summary>
    Task ChangeAsync(Guid id, HeadlessSettings settings);

    Task StartAsync(Guid id);
    Task StopAsync(Guid id);
    Task RemoveAsync(Guid id);

    /// <summary>Changes Fika's settings for all headless clients. They count from the next start of SPT.</summary>
    Task SetWideAsync(FikaWide value);

    /// <summary>Chooses the client mods that headless clients do not get.</summary>
    Task SetSkippedAsync(IReadOnlyList<int> modIds);

    IReadOnlyList<string> Log(Guid id);
}

internal sealed class HeadlessControl(
    HeadlessStore store, GameCopies copies, HeadlessFleet fleet, IFikaHeadless fika, IEnumerable<IHeadlessPlace> places,
    OperationGate gate, StartGuard guard, IServerProcess spt, IModStore mods, SyncSettings sync, UsageReader usage,
    ManagerSettings settings, IHostApplicationLifetime lifetime) : IHeadlessControl
{
    private string? WhyNot => places.Any(place => place.WhyNot is null) ? null
        : "For now, headless clients need the SPT Server Manager without Docker, on Windows. Docker comes in a later version.";

    public HeadlessPage Read()
    {
        var list = store.Load();
        var use = usage.Read();
        return new HeadlessPage(
            WhyNot, list.Folder, list.GameFolder, copies.View(list), settings.BackendIp, HeadlessRules.NextPort(list.Clients, IsFree),
            use.MemoryTotal - use.Memory, fika.ReadWide(), sync.Find() is null ? ModsOf(list) : null,
            list.Clients.Select(client => new HeadlessClientView(client.Id, client.Settings, fleet.View(client.Id), fleet.RaidWarning(client.Id))).ToList());
    }

    public void SetGame(string gameFolder, string folder)
    {
        RefuseIfNotHere();
        if (fleet.AnyActive) throw RefusedException.Conflict("Stop the headless clients first. They use the copy of the game.");
        copies.Begin(gameFolder, folder, () =>
        {
            if (spt.State == ServerState.Running) fleet.Resume(spt);
        }, lifetime.ApplicationStopping);
    }

    public Task CreateAsync(HeadlessSettings wanted) => EditAsync(async ct =>
    {
        RefuseIfNotHere();
        copies.Ready();
        var list = store.Load();
        HeadlessRules.Check(wanted, list.Clients);
        RefuseOtherPlaces(wanted);
        var profile = await fika.ProfileAsync(list.Clients.Select(client => client.ProfileId).OfType<string>().ToHashSet(), ct);
        var client = new HeadlessClient(Guid.NewGuid(), profile, wanted with { Name = wanted.Name.Trim() });
        store.Save(list with { Clients = [.. list.Clients, client] });
        fika.Name(profile, client.Settings.Name);
        if (spt.State == ServerState.Running) await fleet.StartAsync(client, ct);
    });

    public Task ChangeAsync(Guid id, HeadlessSettings wanted) => EditAsync(_ =>
    {
        var (list, old) = Find(id);
        HeadlessRules.Check(wanted, list.Clients.Where(client => client.Id != id));
        RefuseOtherPlaces(wanted);
        var client = old with { Settings = wanted with { Name = wanted.Name.Trim() } };
        store.Save(list with { Clients = list.Clients.Select(other => other.Id == id ? client : other).ToList() });
        if (client.ProfileId is { } profile) fika.Name(profile, client.Settings.Name);
        fleet.Renew(id);
        return Task.CompletedTask;
    });

    public Task StartAsync(Guid id) => EditAsync(ct =>
    {
        RefuseIfNotHere();
        var client = Find(id).Client;
        return spt.State == ServerState.Running ? fleet.StartAsync(client, ct) : throw RefusedException.Conflict("Start SPT first.");
    });

    // Always allowed, also while something else is going on.
    public Task StopAsync(Guid id) => fleet.StopAsync(Find(id).Client.Id, CancellationToken.None);

    public Task RemoveAsync(Guid id) => EditAsync(async _ =>
    {
        var client = Find(id).Client;
        await fleet.StopAsync(id, CancellationToken.None);
        if (store.Load() is { Folder: { } folder }) await new ClientFolder(copies.CopyIn(folder), id).DeleteAsync();
        var list = store.Load();
        store.Save(list with { Clients = list.Clients.Where(other => other.Id != id).ToList() });
        if (client.ProfileId is { } profile) fika.Name(profile, null);
    });

    public Task SetWideAsync(FikaWide value) => EditAsync(_ =>
    {
        fika.WriteWide(value);
        return Task.CompletedTask;
    });

    public Task SetSkippedAsync(IReadOnlyList<int> modIds) => EditAsync(_ =>
    {
        var list = store.Load();
        store.Save(list with { SkipMods = ModsOf(list).Select(mod => mod.Id).Intersect(modIds).ToList() });
        fleet.Renew();
        return Task.CompletedTask;
    });

    public IReadOnlyList<string> Log(Guid id) => fleet.Log(Find(id).Client);

    // Mods are not changed meanwhile, which could need the same files.
    private Task EditAsync(Func<CancellationToken, Task> work) => gate.Begin(Operation.Headless(), guard.RefuseWhileUndoIsUnfinished, work);

    private (HeadlessList List, HeadlessClient Client) Find(Guid id)
    {
        var list = store.Load();
        return (list, list.Clients.FirstOrDefault(client => client.Id == id)
            ?? throw new RefusedException(StatusCodes.Status404NotFound, "This headless client was removed."));
    }

    private List<HeadlessModView> ModsOf(HeadlessList list) => mods.Load().Where(mod => !mod.BuiltIn && mod.ClientFiles.Count > 0)
        .Select(mod => new HeadlessModView(mod.ModId, mod.Name, list.SkipMods.Contains(mod.ModId))).ToList();

    private void RefuseIfNotHere()
    {
        if (WhyNot is { } reason) throw RefusedException.Conflict(reason);
    }

    private void RefuseOtherPlaces(HeadlessSettings wanted)
    {
        if (!places.Any(place => place.Kind == wanted.Place && place.WhyNot is null))
            throw new HeadlessRefusedException("This panel cannot run this kind of headless client yet.");
    }

    private static bool IsFree(int port)
    {
        try
        {
            return IPGlobalProperties.GetIPGlobalProperties().GetActiveUdpListeners().All(used => used.Port != port);
        }
        catch (Exception e) when (e is NetworkInformationException or PlatformNotSupportedException)
        {
            return true; // Not known here.
        }
    }
}
