using Manager.Core.Forge;
using Manager.Core.GitHub;

namespace Manager.Core.Mods;

/// <summary>A mod that comes along with an entry, as it was planned when the entry was added.</summary>
public sealed record QueuedExtra(int ModId, string Name, string Version, IReadOnlyList<string> NeededBy);

/// <summary>An archive that waits with its entry. File is its name in the queue's folder.</summary>
public sealed record QueuedArchive(string File, IReadOnlyList<string> Adds);

/// <summary>Something that was asked for and waits for the others.</summary>
/// <param name="ModIds">The mods it changes: two for Fika, none for an archive that holds a new mod.</param>
/// <param name="Version">What it would have been when it was added. The newest one then is used.</param>
/// <param name="Repairs">Whether the mod stays as it is, and only gets what it needs.</param>
public sealed record QueueEntry(
    Guid Id, ChangeKind Kind, IReadOnlyList<int> ModIds, string Name, string? Version, IReadOnlyList<QueuedExtra> Extras,
    QueuedArchive? Archive = null, GitHubSource? Source = null, bool Repairs = false)
{
    /// <summary>Whether the mods are already as this entry wants them, or what it was for is gone.</summary>
    public bool IsDone(IReadOnlyList<InstalledMod> installed)
    {
        if (Archive is not null) return false;
        var mods = installed.Where(m => ModIds.Contains(m.ModId)).ToList();
        if (Kind == ChangeKind.Remove) return mods.Count == 0;
        if (Repairs) return mods.Count == 0 || Extras.All(extra => installed.Any(m => m.ModId == extra.ModId && Reaches(m, extra.Version)));
        if (Kind == ChangeKind.Install) return mods.Count > 0;
        if (mods.Count < ModIds.Count) return true;
        return Source is null ? mods.All(m => Reaches(m, Version)) : mods.All(m => m.Source is null || m.Source.Tag == Source.Tag);
    }

    /// <summary>Whether both change the same mod, so that the newer one replaces the older one.</summary>
    public bool Meets(QueueEntry other) =>
        ModIds.Intersect(other.ModIds).Any()
        || (Archive?.Adds ?? []).Intersect(other.Archive?.Adds ?? [], StringComparer.OrdinalIgnoreCase).Any();

    private static bool Reaches(InstalledMod mod, string? version) => ModVersionOrder.Instance.Compare(mod.Version, version) >= 0;
}
