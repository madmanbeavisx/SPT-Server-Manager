using Manager.Core;
using Manager.Core.Mods;

namespace Manager.Tests;

public sealed class BackupSharingTests : IDisposable
{
    private readonly string _temp = Directory.CreateTempSubdirectory("backup-tests-").FullName;
    private readonly ManagerPaths _paths;
    private readonly BackupService _backups;

    public BackupSharingTests()
    {
        _paths = new ManagerPaths(Path.Combine(_temp, "spt"), Path.Combine(_temp, "data"));
        _backups = new BackupService(_paths, TimeProvider.System);
        Write(Path.Combine(_paths.UserMods, "big", "bundle"), "same");
        Write(Path.Combine(_paths.UserMods, "big", "config.json"), "one");
    }

    public void Dispose() => Directory.Delete(_temp, true);

    private static void Write(string file, string text)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        File.WriteAllText(file, text);
    }

    private static string In(string backup, string name) => Path.Combine(backup, "mods", "big", name);

    /// <summary>Whether two names are the same file on disk.</summary>
    private static bool AreOne(string one, string other)
    {
        var text = File.ReadAllText(one);
        File.WriteAllText(one, "probe");
        var same = File.ReadAllText(other) == "probe";
        File.WriteAllText(one, text);
        return same;
    }

    [Fact]
    public void Only_changed_files_are_copied()
    {
        var first = _backups.Create(default);
        File.WriteAllText(Path.Combine(_paths.UserMods, "big", "config.json"), "two");
        File.SetLastWriteTimeUtc(Path.Combine(_paths.UserMods, "big", "config.json"), DateTime.UtcNow.AddMinutes(1));
        var second = _backups.Create(default);

        Assert.Equal("one", File.ReadAllText(In(first, "config.json")));
        Assert.Equal("two", File.ReadAllText(In(second, "config.json")));
        Assert.True(AreOne(In(first, "bundle"), In(second, "bundle")));
    }

    [Fact]
    public void The_live_files_are_never_shared()
    {
        _backups.Create(default);
        var second = _backups.Create(default);
        Write(Path.Combine(_paths.UserMods, "big", "bundle"), "written by a mod");
        Assert.Equal("same", File.ReadAllText(In(second, "bundle")));

        _backups.Restore(second, clientOnly: false);
        Write(Path.Combine(_paths.UserMods, "big", "bundle"), "written again");
        Assert.Equal("same", File.ReadAllText(In(second, "bundle")));
    }

    [Fact]
    public void Deleting_the_older_backup_leaves_the_newer_one()
    {
        var first = _backups.Create(default);
        var second = _backups.Create(default);
        Directory.Delete(first, true);
        Assert.Equal("same", File.ReadAllText(In(second, "bundle")));
    }

    [LinuxFact]
    public void A_link_in_the_older_backup_is_not_followed()
    {
        var first = _backups.Create(default);
        Write(Path.Combine(_temp, "elsewhere", "bundle"), "evil");
        File.SetLastWriteTimeUtc(Path.Combine(_temp, "elsewhere", "bundle"), File.GetLastWriteTimeUtc(In(first, "bundle")));
        Directory.Delete(Path.Combine(first, "mods", "big"), true);
        Directory.CreateSymbolicLink(Path.Combine(first, "mods", "big"), Path.Combine(_temp, "elsewhere"));
        Assert.Equal("same", File.ReadAllText(In(_backups.Create(default), "bundle")));
    }
}
