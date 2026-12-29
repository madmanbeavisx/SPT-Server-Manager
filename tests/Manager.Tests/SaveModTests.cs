using Manager.Core;
using Manager.Core.Server;

namespace Manager.Tests;

public sealed class SaveModTests : IDisposable
{
    private readonly string _temp = Directory.CreateTempSubdirectory("save-mod-").FullName;
    private readonly List<string> _log = [];

    public SaveModTests()
    {
        Directory.CreateDirectory(Source);
        File.WriteAllText(Path.Combine(Source, "SaveOnClose.dll"), "new");
        Directory.CreateDirectory(Paths.UserMods);
    }

    public void Dispose() => Directory.Delete(_temp, true);

    private string Source => Path.Combine(_temp, "source");
    private ManagerPaths Paths => new(Path.Combine(_temp, "spt"), Path.Combine(_temp, "data"));
    private string Target => Path.Combine(Paths.UserMods, "spt-server-manager");
    private string TargetFile => Path.Combine(Target, "SaveOnClose.dll");

    private void Apply() => new SaveMod(Source, Paths, _log.Add).Apply();

    // The Forge only takes a download whose server mods are in this folder. In the image it is next to the program.
    [Fact]
    public void The_download_has_it_where_the_Forge_wants_server_mods()
    {
        Assert.Equal(Path.Combine(_temp, "SPT_Runtime", "user", "mods", SaveMod.Folder), new Manager.Web.StandaloneHome(_temp).SaveMod);
    }

    [Fact]
    public void It_is_put_in_place()
    {
        Apply();

        Assert.Equal("new", File.ReadAllText(TargetFile));
        Assert.Empty(_log);
    }

    [Fact]
    public void Another_version_and_whatever_else_is_there_is_replaced()
    {
        Directory.CreateDirectory(Target);
        File.WriteAllText(TargetFile, "old");
        File.WriteAllText(Path.Combine(Target, "Old.dll"), "old");

        Apply();

        Assert.Equal([TargetFile], Directory.GetFileSystemEntries(Target));
        Assert.Equal("new", File.ReadAllText(TargetFile));
    }

    [Fact]
    public void The_same_version_is_left_alone()
    {
        Apply();
        var then = new DateTime(2020, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        File.SetLastWriteTimeUtc(TargetFile, then);

        Apply();

        Assert.Equal(then, File.GetLastWriteTimeUtc(TargetFile));
    }

    [Fact]
    public void A_file_in_its_place_is_replaced()
    {
        File.WriteAllText(Target, "in the way");

        Apply();

        Assert.Equal("new", File.ReadAllText(TargetFile));
    }

    [Fact]
    public void Trouble_is_reported_and_does_not_keep_SPT_from_starting()
    {
        Directory.CreateDirectory(Target);
        File.WriteAllText(TargetFile, "old");
        Directory.Delete(Source, true);

        Apply();

        Assert.Contains("last minute", Assert.Single(_log));
        Assert.Equal("old", File.ReadAllText(TargetFile));
    }
}
