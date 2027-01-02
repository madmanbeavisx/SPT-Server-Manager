using Manager.Core.Forge;

namespace Manager.Core.Mods;

/// <summary>What an installed mod lacks, for the user. CanFix is false if the manager can only tell.</summary>
public sealed record UnmetNeed(string Text, bool CanFix);

/// <summary>Finds installed mods that need a mod which is missing or too old. An author can add that after the install.</summary>
public sealed class DependencyCheck(IForgeClient forge, string sptVersion)
{
    /// <summary>By the ID of the mod that lacks something.</summary>
    public async Task<IReadOnlyDictionary<int, UnmetNeed>> FindAsync(IReadOnlyList<InstalledMod> installed, CancellationToken ct)
    {
        var needs = await forge.GetDependenciesAsync(UploadedMods.ForgeVersions(installed), sptVersion, ct);
        var found = new Dictionary<int, UnmetNeed>();
        foreach (var mod in installed)
        {
            if (!needs.TryGetValue(mod.ModId, out var list)) continue;
            var unmet = new List<UnmetNeed>();
            foreach (var need in list)
                if (await UnmetAsync(mod, need, installed, ct) is { } lack) unmet.Add(lack);
            if (unmet.Count > 0)
                found[mod.ModId] = new UnmetNeed(string.Join(' ', unmet.Select(u => u.Text)), unmet.All(u => u.CanFix));
        }
        return found;
    }

    private async Task<UnmetNeed?> UnmetAsync(
        InstalledMod mod, ForgeDependency need, IReadOnlyList<InstalledMod> installed, CancellationToken ct)
    {
        // Fika's own two mods are kept as a pair.
        if (FikaMods.Contains(mod.ModId) && FikaMods.Contains(need.ModId)) return null;
        var canFix = need is { Version: not null, Conflict: false } && !FikaMods.Contains(need.ModId);
        if (installed.FirstOrDefault(m => m.ModId == need.ModId) is not { } present)
        {
            // It may have come as a file or from GitHub, which leaves only its name to go by.
            if (installed.Any(m => UploadedMods.Contains(m.ModId) && Plain(m.Name) == Plain(need.Name))) return null;
            return new UnmetNeed($"Needs {need.Name}, which is not installed{Why(need)}.", canFix);
        }

        // The Forge cannot judge a version that is not from there.
        if (!FikaMods.Contains(present.ModId) && !UploadedMods.IsFromForge(present)) return null;
        if (need.Version is not { } newest || ModVersionOrder.Instance.Compare(present.Version, newest.Version) >= 0) return null;
        // There is a newer one that fits, but the older one may fit as well.
        var accepted = await forge.GetAcceptedAsync(mod.ModId, mod.Version, ct);
        if (!accepted.TryGetValue(need.ModId, out var versions) || versions.Count == 0
            || versions.Any(v => ModVersionOrder.Same(v, present.Version))) return null;
        return new UnmetNeed($"Needs a newer {need.Name} than {present.Version}{Why(need)}.", canFix);
    }

    private string Why(ForgeDependency need) =>
        need.Conflict ? ". No version of it suits every mod that needs it"
        : need.Version is null ? $" and has no version for SPT {sptVersion}" : "";

    private static string Plain(string name) => string.Concat(name.Where(char.IsLetterOrDigit)).ToLowerInvariant();
}
