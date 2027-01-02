using Manager.Core.Forge;
using Manager.Core.Mods;

namespace Manager.Web;

/// <param name="Lacks">What it needs and does not have.</param>
/// <param name="Fix">The mod to put right, if the manager can get what it lacks.</param>
/// <param name="Untested">Whether the update is a Fika that this SPT was not tested with.</param>
internal sealed record InstalledRow(
    IReadOnlyList<int> Ids, string Name, string Version, string? Url, bool Server, bool Client,
    bool BuiltIn, string? Update, bool Unsupported, string? Note, bool Uploaded, bool Untested = false, string? Lacks = null, int? Fix = null,
    bool FromForge = false);

/// <param name="UpdatesChecked">When it was last found out which updates there are.</param>
/// <param name="ForgeNote">What it means for the mods from the Forge that it is away, or null.</param>
internal sealed record InstalledMods(
    IReadOnlyList<InstalledRow> Mods, IReadOnlyList<string> ByHand, string? UpdatesError, DateTimeOffset? UpdatesChecked, string? ForgeNote);

internal interface IInstalledList
{
    Task<InstalledMods> GetAsync();
}

/// <summary>The installed mods as the page shows them: Fika first and as one, then the others by name.</summary>
internal sealed class InstalledList(IModStore store, IModFiles files, IUpdateChecker updates, ManagerSettings settings) : IInstalledList
{
    public async Task<InstalledMods> GetAsync()
    {
        var installed = store.Load();
        var byHand = files.AddedByHand(installed); // Before the wait, in which a mod may be installed.
        var news = await updates.GetAsync(installed);

        var rows = new List<InstalledRow>();
        var fika = installed.Where(m => FikaMods.Contains(m.ModId)).OrderByDescending(m => m.ModId == FikaMods.Server).ToList();
        if (fika.Count > 0) rows.Add(FikaRow(fika, news.Report) with { Lacks = fika.Select(m => news.Unmet?.GetValueOrDefault(m.ModId)?.Text).FirstOrDefault(t => t is not null) });
        rows.AddRange(installed
            .Where(m => !FikaMods.Contains(m.ModId))
            .OrderBy(m => m.Name, StringComparer.OrdinalIgnoreCase)
            .Select(m => Row([m.ModId], m.Name, [m], news.Report, UpdateOf(m, news.Report), null) with
            {
                Lacks = news.Unmet?.GetValueOrDefault(m.ModId)?.Text,
                Fix = news.Unmet?.GetValueOrDefault(m.ModId) is { CanFix: true } ? m.ModId : null,
            }));
        return new InstalledMods(rows, byHand, news.Error, news.Checked, news.ForgeNote);
    }

    // The two only change together, so an update needs one version for both.
    private InstalledRow FikaRow(IReadOnlyList<InstalledMod> parts, UpdateReport? report)
    {
        var updated = parts.Any(m => UpdateOf(m, report) is not null);
        var versions = parts.Select(m => UpdateOf(m, report) ?? m.Version).ToList();
        var same = versions.All(v => ModVersionOrder.Same(v, versions[0]));
        var update = updated && same && settings.FikaPin is null ? versions[0] : null;
        return Row([FikaMods.Server, FikaMods.Client], "Fika", parts, report, update,
            updated && settings.FikaPin is { } pin ? $"There is a newer one, but FIKA_VERSION in compose.yaml holds Fika at {pin}."
            : updated && !same ? "An update has to wait until both parts of Fika have the same new version." : null) with
        {
            Untested = update is not null && ModVersionOrder.Instance.Compare(update, settings.TestedFika) > 0,
        };
    }

    private static InstalledRow Row(
        IReadOnlyList<int> ids, string name, IReadOnlyList<InstalledMod> parts, UpdateReport? report, string? update, string? note)
    {
        var blocked = parts.Select(m => report?.Blocked.GetValueOrDefault(m.ModId)).FirstOrDefault(reason => reason is not null);
        return new InstalledRow(
            ids, name, parts[0].Version, ModPage.Of(parts[0]),
            parts.Any(m => m.ServerFiles.Count > 0), parts.Any(m => m.ClientFiles.Count > 0),
            parts.Any(m => m.BuiltIn), update,
            parts.Any(m => report?.Incompatible.Contains(m.ModId) == true),
            note ?? (blocked is null ? null : $"There is an update, but it cannot be installed: {blocked}"),
            UploadedMods.IsOwnFile(parts[0]), FromForge: UploadedMods.IsFromForge(parts[0]));
    }

    private static string? UpdateOf(InstalledMod mod, UpdateReport? report) => report?.Updates.GetValueOrDefault(mod.ModId)?.Version;
}
