namespace Manager.Core.Server;

/// <summary>SPT's own settings files, and how changes in them survive a new SPT (Strategy).</summary>
public interface IKeptSettings : IServerSettings
{
    /// <summary>The files that may be changed.</summary>
    IEnumerable<string> Names();

    /// <summary>Call after a file was changed on the page.</summary>
    void Keep(string name);
}

/// <summary>For an SPT folder of the user's own: its files stay as they are, and nothing is put over them (Null Object).</summary>
public sealed class SettingsInPlace(string configsDir) : IKeptSettings
{
    public IEnumerable<string> Names() => ConfigOverlay.NamesIn(configsDir);

    public void Keep(string name) { }

    public void Apply() { }

    public void Capture() { }
}
