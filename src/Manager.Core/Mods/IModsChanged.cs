namespace Manager.Core.Mods;

/// <summary>Told when the installed mods are not what they were: after a change, and after an undo (Observer).</summary>
public interface IModsChanged
{
    void ModsChanged(IReadOnlyList<InstalledMod> mods);
}
