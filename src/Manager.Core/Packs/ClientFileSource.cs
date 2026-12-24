using Manager.Core.Archives;
using Manager.Core.Mods;
using static Manager.Core.Mods.LinkSafeFiles;

namespace Manager.Core.Packs;

/// <summary>Finds the files of client mods that the manager keeps for players.</summary>
internal static class ClientFileSource
{
    /// <summary>
    /// Gives a client file of a mod to <paramref name="use"/>: where it is, and the names of its path. The list is a
    /// file on disk, so its paths are checked like any others.
    /// </summary>
    public static void Use(ManagerPaths paths, InstalledMod mod, string path, Action<string, string[]> use)
    {
        var root = paths.ClientFiles(mod.ModId);
        try
        {
            var parts = ArchivePaths.Split(path);
            var source = Join(root, parts);
            if (IsLink(root) || FirstLink(root, parts) >= 0 || IsSpecial(source)) throw new IOException("Not a normal file.");
            use(source, parts);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ModRefusedException)
        {
            throw new IOException($"The file {path} of {mod.Name} cannot be read.", e);
        }
    }
}
