using Manager.Core.Archives;
using Manager.Core.Mods;

namespace Manager.Core.Packs;

/// <summary>A file for players that is not from an installed mod.</summary>
/// <param name="Path">Starts with BepInEx.</param>
/// <param name="Source">Where it is on the server.</param>
public sealed record ExtraClientFile(string Path, string Source, PackUse Pack = PackUse.Always);

/// <summary>Whether a file is in the player pack. Sync mods get all of them.</summary>
public enum PackUse
{
    Always,

    /// <summary>Only if a mod has a file of its own there, which it replaces.</summary>
    InPlaceOfAMod,
    Never,
}

/// <summary>Files that players get besides those of the installed mods.</summary>
public interface IClientExtras
{
    /// <summary>What the list of mods in the pack calls them.</summary>
    string Name { get; }

    IReadOnlyList<ExtraClientFile> Files();
}

/// <summary>
/// The one list of what players get, for the pack and for sync mods, so that the two only differ in what is not for
/// everyone. An extra file takes the place of a mod's file with the same path.
/// </summary>
internal sealed class ClientFileSet
{
    private readonly ManagerPaths _paths;
    private readonly List<(InstalledMod Mod, string Path)> _ofMods;
    private readonly IReadOnlyList<ExtraClientFile> _extras;

    /// <param name="forGroups">For the pack: the files that some players may not have. Null for all files.</param>
    public ClientFileSet(ManagerPaths paths, IReadOnlyList<InstalledMod> mods, IClientExtras? extras, Func<string, bool>? forGroups = null)
    {
        _paths = paths;
        _extras = extras?.Files() ?? [];
        if (forGroups is not null)
        {
            var ofMods = mods.SelectMany(mod => mod.ClientFiles).Select(file => file.Path.Replace('\\', '/')).ToHashSet(StringComparer.OrdinalIgnoreCase);
            _extras = _extras.Where(file => !forGroups(file.Path)
                && (file.Pack == PackUse.Always || file.Pack == PackUse.InPlaceOfAMod && ofMods.Contains(file.Path))).ToList();
        }
        var replaced = _extras.Select(file => file.Path).ToHashSet(StringComparer.OrdinalIgnoreCase);
        _ofMods = mods.SelectMany(mod => mod.ClientFiles, (mod, file) => (mod, file.Path))
            .Where(file => file.Path.Replace('\\', '/') is var path && !replaced.Contains(path) && forGroups?.Invoke(path) != true).ToList();
        Paths = [.. _ofMods.Select(file => file.Path), .. _extras.Select(file => file.Path)];
        // A mod that is only for a group is not named either.
        Names = [.. mods.Where(mod => mod.ClientFiles.Count > 0 && (forGroups is null || !mod.ClientFiles.All(file => forGroups(file.Path.Replace('\\', '/'))))).Select(mod => $"{mod.Name} {mod.Version}"),
            .. _extras.Count > 0 ? [extras!.Name] : Array.Empty<string>()];
    }

    public IReadOnlyList<string> Paths { get; }

    /// <summary>What the files are from.</summary>
    public IReadOnlyList<string> Names { get; }

    /// <summary>Gives each file to <paramref name="use"/>: where it is, and the names of its path.</summary>
    public void Each(Action<string, string[]> use)
    {
        foreach (var (mod, path) in _ofMods) ClientFileSource.Use(_paths, mod, path, use);
        foreach (var extra in _extras) use(extra.Source, ArchivePaths.Split(extra.Path));
    }
}
