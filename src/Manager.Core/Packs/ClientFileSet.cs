using Manager.Core.Archives;
using Manager.Core.Mods;

namespace Manager.Core.Packs;

/// <summary>A file for players that is not from an installed mod.</summary>
/// <param name="Path">Starts with BepInEx.</param>
/// <param name="Source">Where it is on the server.</param>
public sealed record ExtraClientFile(string Path, string Source);

/// <summary>Files that players get besides those of the installed mods.</summary>
public interface IClientExtras
{
    /// <summary>What the list of mods in the pack calls them.</summary>
    string Name { get; }

    IReadOnlyList<ExtraClientFile> Files();
}

/// <summary>
/// The one list of what players get, for the pack and for sync mods, so that the two cannot differ. An extra file
/// takes the place of a mod's file with the same path.
/// </summary>
internal sealed class ClientFileSet
{
    private readonly ManagerPaths _paths;
    private readonly List<(InstalledMod Mod, string Path)> _ofMods;
    private readonly IReadOnlyList<ExtraClientFile> _extras;

    public ClientFileSet(ManagerPaths paths, IReadOnlyList<InstalledMod> mods, IClientExtras? extras)
    {
        _paths = paths;
        _extras = extras?.Files() ?? [];
        var replaced = _extras.Select(file => file.Path).ToHashSet(StringComparer.OrdinalIgnoreCase);
        _ofMods = mods.SelectMany(mod => mod.ClientFiles, (mod, file) => (mod, file.Path))
            .Where(file => !replaced.Contains(file.Path.Replace('\\', '/'))).ToList();
        Paths = [.. _ofMods.Select(file => file.Path), .. _extras.Select(file => file.Path)];
        Names = [.. mods.Where(mod => mod.ClientFiles.Count > 0).Select(mod => $"{mod.Name} {mod.Version}"),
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
