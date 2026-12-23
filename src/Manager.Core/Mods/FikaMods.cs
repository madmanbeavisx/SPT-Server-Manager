namespace Manager.Core.Mods;

/// <summary>Fika's two mods on the Forge. They are built in, and always change together.</summary>
public static class FikaMods
{
    public const int Server = 2357;
    public const int Client = 2326;

    public static bool Contains(int modId) => modId is Server or Client;
}
