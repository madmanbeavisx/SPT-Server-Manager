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
/// <param name="Unknown">Those that only the user can check.</param>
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
            var newest = await ForgeLimit.RunAsync(ForgeLimit.Usual, time, ct, forge.GetNewestSptAsync, "GitHub");
            if (newest is not null && ModVersionOrder.Instance.Compare(newest.Version, settings.SptVersion) > 0)
                versions = versions with { Newest = newest.Version, Url = newest.Url };
            if (next is null || next.Spt == settings.SptVersion) return versions;

            next = await CheckModsAsync(next, ct);
            versions = versions with { Next = next };
            return settings.FikaPin is not { } pin ? versions : versions with
            {
                Next = next with
                {
                    PinFits = await ForgeLimit.RunAsync(ForgeLimit.Usual, time, ct, limited => SupportsAsync(FikaMods.Server, pin, next.Spt, limited), "GitHub"),
                },
            };
        }
        catch (ForgeUnavailableException e)
        {
            return versions with { Error = "Not everything could be checked. " + text.Describe(e).Text };
        }
    }

    // Without the Forge, the user has to look after its mods as well.
    private async Task<NextVersions> CheckModsAsync(NextVersions next, CancellationToken ct)
    {
        var installed = store.Load();
        var mods = installed.Where(m => !FikaMods.Contains(m.ModId)).OrderBy(m => m.Name, StringComparer.OrdinalIgnoreCase).ToList();
        var all = next with { Unknown = mods.Select(m => m.Name).ToList() };
        if (!mods.Any(UploadedMods.IsFromForge)) return all;
        try
        {
            return await ForgeLimit.RunAsync(ForgeLimit.Usual, time, ct, async limited =>
            {
                var report = await forge.GetUpdatesAsync(UploadedMods.ForgeVersions(installed), next.Spt, limited);

                // The Forge offers updates without saying whether the installed version would do.
                var needUpdate = new List<string>();
                foreach (var mod in mods.Where(m => report.Updates.ContainsKey(m.ModId)))
                    if (!await SupportsAsync(mod.ModId, mod.Version, next.Spt, limited)) needUpdate.Add(mod.Name);

                return next with
                {
                    Unsupported = mods.Where(m => report.Incompatible.Contains(m.ModId)).Select(m => m.Name).ToList(),
                    NeedUpdate = needUpdate,
                    Unknown = mods.Where(m => !UploadedMods.IsFromForge(m)).Select(m => m.Name).ToList(),
                };
            });
        }
        catch (ForgeUnavailableException)
        {
            return all;
        }
    }

    private async Task<bool> SupportsAsync(int modId, string version, string spt, CancellationToken ct) =>
        (await forge.GetModAsync(modId, spt, version, ct)).Version is not null;
}
