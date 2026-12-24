namespace Manager.Core.Mods;

/// <summary>
/// Mods that were uploaded and that the Forge knows nothing about. The manager numbers them itself, below zero, so
/// that they never meet the Forge's numbers. Their version is the day of the upload.
/// </summary>
public static class UploadedMods
{
    public static bool Contains(int modId) => modId < 0;

    public static int NextId(IReadOnlyList<InstalledMod> installed) =>
        installed.Select(m => m.ModId).Append(0).Min() - 1;

    /// <summary>The mods that the Forge can be asked about, with their versions.</summary>
    public static Dictionary<int, string> ForgeVersions(IReadOnlyList<InstalledMod> installed) =>
        installed.Where(m => !Contains(m.ModId)).ToDictionary(m => m.ModId, m => m.Version);
}
