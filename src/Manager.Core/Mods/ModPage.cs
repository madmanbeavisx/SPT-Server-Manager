namespace Manager.Core.Mods;

/// <summary>Where people can read about a mod.</summary>
public static class ModPage
{
    /// <summary>Null for a mod that was uploaded. The Forge corrects the last part of the address itself.</summary>
    public static string? Of(InstalledMod mod) =>
        mod.Source?.Page ?? (FikaMods.Contains(mod.ModId) ? FikaFromGitHub.PageOf(mod.ModId) : UploadedMods.Contains(mod.ModId) ? null : $"https://sp-mod.com/mod/{mod.ModId}/mod");
}
