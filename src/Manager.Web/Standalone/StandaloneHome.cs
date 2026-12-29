namespace Manager.Web;

/// <summary>The folder that the version without Docker was extracted to.</summary>
internal sealed record StandaloneHome(string Root)
{
    /// <summary>Names the folder when it cannot be told from the program's place, as in tests.</summary>
    public const string Setting = "STANDALONE_DIR";

    /// <summary>Only the download for Windows or Linux has this file, next to the program in the folder "app".</summary>
    private const string Marker = "standalone";

    public string Dotnet => Path.Combine(Root, "dotnet");
    public string Data => Path.Combine(Root, "data");

    /// <summary>Where the manager puts an SPT that it sets up itself.</summary>
    public string Spt => Path.Combine(Root, "spt");

    /// <summary>The manager's own server mod. The Forge only takes downloads that have server mods in this folder.</summary>
    public string SaveMod => Path.Combine(Root, "SPT_Runtime", "user", "mods", Manager.Core.Server.SaveMod.Folder);

    /// <summary>Null in the container.</summary>
    public static StandaloneHome? Find()
    {
        if (Environment.GetEnvironmentVariable(Setting) is { Length: > 0 } named) return new StandaloneHome(Path.GetFullPath(named));
        var program = Path.TrimEndingDirectorySeparator(AppContext.BaseDirectory);
        return File.Exists(Path.Combine(program, Marker)) ? new StandaloneHome(Path.GetDirectoryName(program)!) : null;
    }
}
