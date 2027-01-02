using Manager.Core.GitHub;

namespace Manager.Core.Mods;

/// <summary>
/// A file the manager put in place, with the hash it had when shipped. The path uses '/' and is relative
/// to user/mods for server files, and to the mod's client folder for client files.
/// </summary>
public record InstalledFile(string Path, string Sha256);

/// <param name="Source">Where it came from if that is GitHub. Lists from before 1.7 do not have it.</param>
/// <param name="OwnFile">Whether it once came from the Forge, and an uploaded file took its place.</param>
public record InstalledMod(
    int ModId,
    string Guid,
    string Name,
    string Version,
    int VersionId,
    bool BuiltIn,
    IReadOnlyList<int> DependsOn,
    IReadOnlyList<InstalledFile> ServerFiles,
    IReadOnlyList<InstalledFile> ClientFiles,
    GitHubSource? Source = null,
    bool OwnFile = false);
