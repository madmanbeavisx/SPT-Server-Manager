namespace Manager.Core.Mods;

/// <summary>
/// Tells mods from the Forge and others apart. The manager numbers the others itself, below zero, so that they never
/// meet the Forge's numbers. A mod from the Forge that a file or GitHub took over keeps its number, because other mods
/// may need it. The version of an upload is its day.
/// </summary>
public static class UploadedMods
{
    public static bool Contains(int modId) => modId < 0;

    /// <summary>Whether the Forge has this mod's updates. Fika's come from GitHub.</summary>
    public static bool IsFromForge(InstalledMod mod) =>
        !Contains(mod.ModId) && !FikaMods.Contains(mod.ModId) && mod is { Source: null, OwnFile: false };

    /// <summary>Whether it is a plain file from the user, which nobody has updates for.</summary>
    public static bool IsOwnFile(InstalledMod mod) => mod.Source is null && (Contains(mod.ModId) || mod.OwnFile);

    public static int NextId(IReadOnlyList<InstalledMod> installed) =>
        installed.Select(m => m.ModId).Append(0).Min() - 1;

    /// <summary>The mods that the Forge can be asked about, with their versions.</summary>
    public static Dictionary<int, string> ForgeVersions(IReadOnlyList<InstalledMod> installed) =>
        installed.Where(IsFromForge).ToDictionary(m => m.ModId, m => m.Version);
}
