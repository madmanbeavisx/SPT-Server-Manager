using Manager.Core.Forge;
using Manager.Core.Mods;

namespace Manager.Web;

/// <param name="Newest">A newer SPT than this one, or null.</param>
/// <param name="TestedSpt">Newer than <paramref name="Spt"/> until the user updates SPT.</param>
/// <param name="Next">What an update of SPT or of the panel brings, if it brings other versions than these.</param>
/// <param name="Error">Why something is not known.</param>
internal sealed record Versions(
    string Spt, string? Newest, string? Url, string? Fika, string TestedSpt, string TestedFika, string? FikaPin, NextVersions? Next, string? Error);

/// <param name="Panel">The newer panel that brings them, or null if this one does.</param>
/// <param name="Unsupported">Installed mods that have no version for this SPT.</param>
/// <param name="NeedUpdate">Those that have one, but not the installed one.</param>
/// <param name="Unknown">Those the Forge does not know.</param>
/// <param name="PinFits">Whether the Fika that the user holds supports this SPT.</param>
internal sealed record NextVersions(
    string? Panel, string Spt, string Fika, IReadOnlyList<string> Unsupported, IReadOnlyList<string> NeedUpdate,
    IReadOnlyList<string> Unknown, bool PinFits);

internal interface IVersionNews
{
    Task<Versions> ReadAsync(CancellationToken ct);
}

/// <summary>Which SPT and Fika run, what is newer, and what an update would mean for the mods (Facade).</summary>
internal sealed class VersionNews(
    IForgeClient forge, IModStore store, IFikaSetup fika, IPanelUpdates panel, ManagerSettings settings, TimeProvider time, UserText text) : IVersionNews
{
    public async Task<Versions> ReadAsync(CancellationToken ct)
    {
        // The user can do the update of SPT first, and right here.
        var next = settings.NewerSpt is { } spt ? new NextVersions(null, spt, settings.TestedFika, [], [], [], true)
            : (await panel.GetAsync()) is { Newest: { } version, Pair: { } pair } 
                && (pair.Spt != settings.SptVersion || pair.Fika != settings.TestedFika)
            ? new NextVersions(version, pair.Spt, pair.Fika, [], [], [], true) : null;
        var versions = new Versions(settings.SptVersion, null, null, fika.InstalledVersion(), settings.TestedSpt, settings.TestedFika, settings.FikaPin, next, null);
        try
        {
            return await ForgeLimit.RunAsync(ForgeLimit.Usual, time, ct, async limited =>
            {
                if (await forge.GetNewestSptAsync(limited) is { } newest && ModVersionOrder.Instance.Compare(newest.Version, settings.SptVersion) > 0)
                    versions = versions with { Newest = newest.Version, Url = newest.Url };
                return next is null || next.Spt == settings.SptVersion ? versions : versions with { Next = await CheckAsync(next, limited) };
            });
        }
        catch (ForgeUnavailableException e)
        {
            return versions with { Error = "Not everything could be checked. " + text.Describe(e).Text };
        }
    }

    private async Task<NextVersions> CheckAsync(NextVersions next, CancellationToken ct)
    {
        var installed = store.Load();
        var mods = installed.Where(m => !FikaMods.Contains(m.ModId)).OrderBy(m => m.Name, StringComparer.OrdinalIgnoreCase).ToList();
        var report = await forge.GetUpdatesAsync(UploadedMods.ForgeVersions(installed), next.Spt, ct);

        // The Forge offers updates without saying whether the installed version would do.
        var needUpdate = new List<string>();
        foreach (var mod in mods.Where(m => report.Updates.ContainsKey(m.ModId)))
            if (!await SupportsAsync(mod.ModId, mod.Version, next.Spt, ct)) needUpdate.Add(mod.Name);

        return next with
        {
            Unsupported = mods.Where(m => report.Incompatible.Contains(m.ModId)).Select(m => m.Name).ToList(),
            NeedUpdate = needUpdate,
            Unknown = mods.Where(m => UploadedMods.Contains(m.ModId)).Select(m => m.Name).ToList(),
            PinFits = settings.FikaPin is not { } pin || await SupportsAsync(FikaMods.Server, pin, next.Spt, ct),
        };
    }

    private async Task<bool> SupportsAsync(int modId, string version, string spt, CancellationToken ct) =>
        (await forge.GetModAsync(modId, spt, version, ct)).Version is not null;
}
