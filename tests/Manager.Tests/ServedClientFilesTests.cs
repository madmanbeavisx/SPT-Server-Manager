using Manager.Core;
using Manager.Core.Mods;
using Manager.Core.Packs;

namespace Manager.Tests;

public sealed class ServedClientFilesTests : IDisposable
{
    private readonly string _temp = Directory.CreateTempSubdirectory("served-tests-").FullName;
    private readonly ManagerPaths _paths;
    private readonly string _root;
    private readonly ServedClientFiles _served;

    public ServedClientFilesTests()
    {
        _root = Path.Combine(_temp, "BepInEx");
        _paths = new ManagerPaths(Path.Combine(_temp, "spt"), Path.Combine(_temp, "data")) { ServedClient = _root };
        _served = new ServedClientFiles(_paths);
    }

    public void Dispose() => Directory.Delete(_temp, true);

    private InstalledMod Mod(int id, string version, params string[] files)
    {
        foreach (var file in files)
        {
            var path = Path.Combine(_paths.ClientFiles(id), file);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, $"{version} {file}");
        }
        return new InstalledMod(id, "guid." + id, "Mod " + id, version, id, false, [], [],
            files.Select(f => new InstalledFile(f, "hash")).ToList());
    }

    private string[] Files() => Directory.Exists(_root)
        ? Directory.EnumerateFiles(_root, "*", SearchOption.AllDirectories)
            .Select(f => Path.GetRelativePath(_root, f).Replace('\\', '/')).Order(StringComparer.Ordinal).ToArray()
        : [];

    private string Read(string file) => File.ReadAllText(Path.Combine(_root, file));

    [Fact]
    public void Client_files_of_all_mods_are_in_one_folder()
    {
        _served.ModsChanged([Mod(1, "1", "BepInEx/plugins/One/one.dll"), Mod(2, "2", "BepInEx/patchers/two.dll")]);

        Assert.Equal(["patchers/two.dll", "plugins/One/one.dll"], Files());
        Assert.Equal("1 BepInEx/plugins/One/one.dll", Read("plugins/One/one.dll"));
    }

    [Fact]
    public void Follows_updates_and_removals()
    {
        _served.ModsChanged([Mod(1, "1", "BepInEx/plugins/One/a.dll", "BepInEx/plugins/One/b.dll"), Mod(2, "1", "BepInEx/plugins/Two/c.dll")]);
        _served.ModsChanged([Mod(1, "2", "BepInEx/plugins/One/b.dll")]);

        Assert.Equal(["plugins/One/b.dll"], Files());
        Assert.Equal("2 BepInEx/plugins/One/b.dll", Read("plugins/One/b.dll"));
        Assert.False(Directory.Exists(Path.Combine(_root, "plugins", "Two")));

        _served.ModsChanged([]);
        Assert.Empty(Files());
    }

    [Fact]
    public void Files_with_the_same_size_and_date_are_not_read()
    {
        var mod = Mod(1, "1", "BepInEx/plugins/a.dll");
        _served.ModsChanged([mod]);
        var source = Path.Combine(_paths.ClientFiles(1), "BepInEx/plugins/a.dll");
        using (new FileStream(source, FileMode.Open, FileAccess.Read, FileShare.None)) _served.ModsChanged([mod]); // Reading it would fail.
        Assert.Equal(["plugins/a.dll"], Files());
    }

    [Fact]
    public void Unchanged_files_are_left_alone()
    {
        var mod = Mod(1, "1", "BepInEx/plugins/a.dll");
        _served.ModsChanged([mod]);
        var time = new DateTime(2020, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        File.SetLastWriteTimeUtc(Path.Combine(_root, "plugins", "a.dll"), time);

        _served.ModsChanged([mod, Mod(2, "1", "BepInEx/plugins/b.dll")]);

        Assert.Equal(time, File.GetLastWriteTimeUtc(Path.Combine(_root, "plugins", "a.dll")));
    }

    [Fact]
    public void Two_spellings_of_a_folder_are_one()
    {
        _served.ModsChanged([Mod(1, "1", "BepInEx/Plugins/Shared/a.dll"), Mod(2, "1", "bepinex/plugins/shared/b.dll")]);

        Assert.Equal(["plugins/Shared/a.dll", "plugins/Shared/b.dll"], Files());
    }

    [Fact]
    public void A_file_can_become_a_folder_and_back()
    {
        _served.ModsChanged([Mod(1, "1", "BepInEx/plugins/x")]);
        _served.ModsChanged([Mod(2, "1", "BepInEx/plugins/x/y.dll")]);
        Assert.Equal(["plugins/x/y.dll"], Files());
        _served.ModsChanged([Mod(1, "1", "BepInEx/plugins/x")]);
        Assert.Equal(["plugins/x"], Files());
    }

    [Fact]
    public void Nothing_is_deleted_if_a_file_cannot_be_read()
    {
        // A sync mod would delete whatever is missing here from every player's game.
        _served.ModsChanged([Mod(1, "1", "BepInEx/plugins/a.dll")]);
        var broken = Mod(2, "1", "BepInEx/plugins/b.dll");
        File.Delete(Path.Combine(_paths.ClientFiles(2), "BepInEx", "plugins", "b.dll"));

        var error = Assert.ThrowsAny<IOException>(() => _served.ModsChanged([broken]));

        Assert.Contains("BepInEx/plugins/b.dll of Mod 2", error.Message);
        Assert.Equal(["plugins/a.dll"], Files());
    }

    [Fact]
    public void Does_nothing_without_a_folder()
    {
        new ServedClientFiles(_paths with { ServedClient = null }).ModsChanged([Mod(1, "1", "BepInEx/plugins/a.dll")]);
        Assert.False(Directory.Exists(_root));
    }

    [LinuxFact]
    public void Only_the_manager_can_write()
    {
        _served.ModsChanged([Mod(1, "1", "BepInEx/plugins/One/a.dll")]);

        const UnixFileMode others = UnixFileMode.GroupWrite | UnixFileMode.OtherWrite;
        foreach (var path in Directory.EnumerateFileSystemEntries(_root, "*", SearchOption.AllDirectories).Append(_root))
        {
            Assert.Equal((UnixFileMode)0, File.GetUnixFileMode(path) & others);
            Assert.True(File.GetUnixFileMode(path).HasFlag(UnixFileMode.OtherRead));
        }
    }

    [Fact]
    public void All_members_of_a_group_are_told()
    {
        var group = new ModsChangedGroup(new Failing(), _served);

        var error = Assert.ThrowsAny<IOException>(() => group.ModsChanged([Mod(1, "1", "BepInEx/plugins/a.dll")]));

        Assert.Equal("Disk trouble.", error.Message);
        Assert.Equal(["plugins/a.dll"], Files());
    }

    private sealed class Failing : IModsChanged
    {
        public void ModsChanged(IReadOnlyList<InstalledMod> mods) => throw new IOException("Disk trouble.");
    }
}
