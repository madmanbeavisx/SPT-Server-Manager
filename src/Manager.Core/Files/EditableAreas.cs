using Manager.Core.Mods;
using Manager.Core.Server;

namespace Manager.Core.Files;

/// <summary>A folder with files to edit, such as one mod. <paramref name="Id"/> is its name in paths.</summary>
public sealed record EditableFolder(string Id, string Name, string Folder);

/// <summary>A kind of file that can be edited: where such files are and what must happen after a change (Strategy).</summary>
public interface IEditableArea
{
    /// <summary>The first name of every path in this area.</summary>
    string Key { get; }

    IReadOnlyList<EditableFolder> Folders();

    /// <summary>Whether a file of the right type may be edited. The path is relative to its folder.</summary>
    bool Allows(string path) => true;

    /// <summary>Called after a file was changed. What it throws is reported, and the file stays changed.</summary>
    void Changed(string path);
}

/// <summary>
/// Server mods, also those added by hand. SPT reads their files when it starts. NarcoNet's config.yaml also says who may
/// have which client mod, which decides what is in the player pack.
/// </summary>
/// <param name="changed">Told when that file changes. The rest has nothing to do with players' files.</param>
public sealed class ServerModArea(ManagerPaths paths, IModStore? store = null, IModsChanged? changed = null) : IEditableArea
{
    public string Key => "server";

    public IReadOnlyList<EditableFolder> Folders() =>
        LinkSafeFiles.IsLink(paths.UserMods) || !Directory.Exists(paths.UserMods)
            ? []
            : Directory.GetDirectories(paths.UserMods)
                .Select(folder => new EditableFolder(Path.GetFileName(folder), Path.GetFileName(folder), folder))
                .ToList();

    public void Changed(string path)
    {
        if (path.Equals("config.yaml", StringComparison.OrdinalIgnoreCase) && store is not null) changed?.ModsChanged(store.Load());
    }
}

/// <summary>Client mods. Players get a change with the next pack or from a sync mod.</summary>
public sealed class ClientModArea(ManagerPaths paths, IModStore store, IModsChanged changed) : IEditableArea
{
    public string Key => "client";

    public IReadOnlyList<EditableFolder> Folders() => store.Load()
        .Where(mod => mod.ClientFiles.Count > 0)
        .Select(mod => new EditableFolder(mod.ModId.ToString(), mod.Name, paths.ClientFiles(mod.ModId)))
        .ToList();

    public void Changed(string path) => changed.ModsChanged(store.Load());
}

/// <summary>SPT's own settings. A change is also saved outside the container, like those made in SPT's panel.</summary>
public sealed class SptSettingsArea(string configs, IKeptSettings kept) : IEditableArea
{
    public string Key => "spt";

    public IReadOnlyList<EditableFolder> Folders() => [new("configs", "SPT settings", configs)];

    public bool Allows(string path) => kept.Names().Contains(path);

    public void Changed(string path) => kept.Keep(path);
}
