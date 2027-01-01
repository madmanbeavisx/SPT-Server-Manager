using System.IO.Compression;
using Manager.Core;
using Manager.Core.Mods;
using Manager.Core.Packs;

namespace Manager.Tests;

public sealed class PlayerPackTests : IDisposable
{
    private const string RemoveList = "REMOVE-THESE-FILES.txt";

    private readonly string _temp = Directory.CreateTempSubdirectory("pack-tests-").FullName;
    private readonly ManagerPaths _paths;
    private readonly PlayerPack _pack;

    public PlayerPackTests()
    {
        _paths = new ManagerPaths(Path.Combine(_temp, "spt"), Path.Combine(_temp, "data"));
        _pack = new PlayerPack(_paths);
    }

    public void Dispose() => Directory.Delete(_temp, true);

    /// <summary>A mod whose client files are on disk, with their own path as content.</summary>
    private InstalledMod Mod(int id, string name, string version, params string[] files)
    {
        foreach (var file in files)
        {
            var path = Path.Combine(_paths.ClientFiles(id), file);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, $"{version} {file}");
        }
        return new InstalledMod(id, "guid." + id, name, version, id, false, [], [],
            files.Select(f => new InstalledFile(f, "hash")).ToList());
    }

    private Dictionary<string, string> Zip()
    {
        using var zip = ZipFile.OpenRead(_pack.File);
        return zip.Entries.ToDictionary(e => e.FullName, e =>
        {
            using var reader = new StreamReader(e.Open());
            return reader.ReadToEnd();
        });
    }

    private string[] ToRemove() => Zip().TryGetValue(RemoveList, out var text)
        ? text.Split("\r\n", StringSplitOptions.RemoveEmptyEntries)[1..]
        : [];

    [Fact]
    public void Pack_holds_client_files_and_a_mod_list()
    {
        var serverOnly = new InstalledMod(3, "guid.3", "Server only", "9.0.0", 3, false, [], [new InstalledFile("s/s.dll", "hash")], []);

        _pack.Rebuild([Mod(1, "One", "1.2.0", "BepInEx/plugins/One/one.dll"), Mod(2, "Two", "2.0.1", "BepInEx/patchers/two.dll"), serverOnly]);

        var zip = Zip();
        Assert.Equal(["BepInEx/patchers/two.dll", "BepInEx/plugins/One/one.dll", "MODS.txt"], zip.Keys.Order(StringComparer.Ordinal));
        Assert.Equal("1.2.0 BepInEx/plugins/One/one.dll", zip["BepInEx/plugins/One/one.dll"]);
        Assert.Contains("One 1.2.0", zip["MODS.txt"]);
        Assert.Contains("Two 2.0.1", zip["MODS.txt"]);
        Assert.DoesNotContain("Server only", zip["MODS.txt"]);
        Assert.Equal(Path.Combine(_paths.DataDir, "pack", "player-pack.zip"), _pack.File);
    }

    [Fact]
    public void Pack_lists_files_to_delete()
    {
        _pack.Rebuild([Mod(1, "One", "1.0.0", "BepInEx/plugins/a.dll", "BepInEx/plugins/b.dll")]);
        Assert.DoesNotContain(RemoveList, Zip().Keys);

        _pack.Rebuild([Mod(1, "One", "2.0.0", "BepInEx/plugins/b.dll")]);
        Assert.Equal(["BepInEx/plugins/a.dll"], ToRemove());

        // Not only the last pack counts, and a restart does not forget.
        new PlayerPack(_paths).Rebuild([Mod(2, "Two", "1.0.0", "BepInEx/plugins/c.dll")]);
        Assert.Equal(["BepInEx/plugins/a.dll", "BepInEx/plugins/b.dll"], ToRemove());

        // Players use Windows, where this is the same file.
        _pack.Rebuild([Mod(3, "Three", "1.0.0", "BepInEx/Plugins/A.dll")]);
        Assert.Equal(["BepInEx/plugins/b.dll", "BepInEx/plugins/c.dll"], ToRemove());

        _pack.Rebuild([]);
        Assert.Equal(["BepInEx/Plugins/A.dll", "BepInEx/plugins/b.dll", "BepInEx/plugins/c.dll"], ToRemove());
    }

    [Fact]
    public void Failed_rebuild_keeps_the_last_good_pack()
    {
        _pack.Rebuild([Mod(1, "One", "1.0.0", "BepInEx/plugins/a.dll")]);
        var before = File.ReadAllBytes(_pack.File);
        var broken = Mod(2, "Two", "1.0.0", "BepInEx/plugins/never.dll", "BepInEx/plugins/gone.dll");
        File.Delete(Path.Combine(_paths.ClientFiles(2), "BepInEx/plugins/gone.dll"));

        var error = Assert.ThrowsAny<IOException>(() => _pack.Rebuild([broken]));

        Assert.Contains("Two", error.Message);
        Assert.DoesNotContain(_temp, error.Message);
        Assert.Equal(before, File.ReadAllBytes(_pack.File));
        // What was in the failed pack was never shipped, so players are not told to delete it.
        _pack.Rebuild([]);
        Assert.Equal(["BepInEx/plugins/a.dll"], ToRemove());
    }

    [Theory]
    [InlineData("not json")]
    [InlineData("null")]
    [InlineData("[null]")]
    [InlineData("""["../../Windows/system.ini"]""")]
    [InlineData("""["EscapeFromTarkov.exe"]""")]
    public void Unreadable_history_is_set_aside(string content)
    {
        var history = Path.Combine(_paths.DataDir, "pack", "shipped.json");
        Directory.CreateDirectory(Path.GetDirectoryName(history)!);
        File.WriteAllText(history, content);

        _pack.Rebuild([Mod(1, "One", "1.0.0", "BepInEx/plugins/a.dll")]);

        Assert.DoesNotContain(RemoveList, Zip().Keys);
        var aside = Assert.Single(Directory.GetFiles(Path.GetDirectoryName(history)!, "shipped.json.broken-*"));
        Assert.Equal(content, File.ReadAllText(aside));
        _pack.Rebuild([]);
        Assert.Equal(["BepInEx/plugins/a.dll"], ToRemove());
    }

    private sealed class Extras(string file) : IClientExtras
    {
        public string Name => "Settings";
        public IReadOnlyList<ExtraClientFile> Files() => [new("BepInEx/config/settings.json", file)];
    }

    /// <summary>Changes a file so that only reading it would show it.</summary>
    private void ChangeUnnoticed(int id, string file)
    {
        var path = Path.Combine(_paths.ClientFiles(id), file);
        var (time, text) = (File.GetLastWriteTimeUtc(path), File.ReadAllText(path));
        File.WriteAllText(path, new string('x', text.Length));
        File.SetLastWriteTimeUtc(path, time);
    }

    [Fact]
    public void A_changed_setting_does_not_pack_the_mods_again()
    {
        var settings = Path.Combine(_temp, "settings.json");
        File.WriteAllText(settings, "one");
        var pack = new PlayerPack(_paths, new Extras(settings));
        var mod = Mod(1, "One", "1.0.0", "BepInEx/plugins/a.dll", "BepInEx/plugins/b.dll");
        pack.Rebuild([mod]);
        ChangeUnnoticed(1, "BepInEx/plugins/a.dll");

        File.WriteAllText(settings, "two");
        pack.Rebuild([mod]);

        var zip = Zip();
        Assert.Equal("two", zip["BepInEx/config/settings.json"]);
        Assert.Equal("1.0.0 BepInEx/plugins/a.dll", zip["BepInEx/plugins/a.dll"]);
        Assert.Equal(["BepInEx/config/settings.json", "BepInEx/plugins/a.dll", "BepInEx/plugins/b.dll", "MODS.txt"], zip.Keys.Order(StringComparer.Ordinal));
    }

    [Fact]
    public void Changed_added_and_removed_mods_are_all_in_the_next_pack()
    {
        _pack.Rebuild([Mod(1, "One", "1.0.0", "BepInEx/plugins/a.dll"), Mod(2, "Two", "1.0.0", "BepInEx/plugins/b.dll"), Mod(3, "Three", "1.0.0", "BepInEx/plugins/c.dll")]);
        _pack.Rebuild([Mod(1, "One", "1.0.0", "BepInEx/plugins/a.dll"), Mod(2, "Two", "2.0.0", "BepInEx/plugins/b.dll"), Mod(4, "Four", "1.0.0", "BepInEx/plugins/d.dll")]);

        var zip = Zip();
        Assert.Equal(["BepInEx/plugins/a.dll", "BepInEx/plugins/b.dll", "BepInEx/plugins/d.dll", "MODS.txt", RemoveList], zip.Keys.Order(StringComparer.Ordinal));
        Assert.Equal("2.0.0 BepInEx/plugins/b.dll", zip["BepInEx/plugins/b.dll"]);
        Assert.Equal(["BepInEx/plugins/c.dll"], ToRemove());
        Assert.Equal("Four 1.0.0\r\nOne 1.0.0\r\nTwo 2.0.0\r\n", zip["MODS.txt"]);
    }

    [Theory]
    [InlineData("player-pack.zip")]
    [InlineData("contents.json")]
    public void A_damaged_file_of_the_last_pack_gives_a_whole_new_one(string file)
    {
        var mod = Mod(1, "One", "1.0.0", "BepInEx/plugins/a.dll");
        _pack.Rebuild([mod]);
        File.WriteAllText(Path.Combine(_paths.Pack, file), "broken");
        _pack.Rebuild([mod]);
        Assert.Equal("1.0.0 BepInEx/plugins/a.dll", Zip()["BepInEx/plugins/a.dll"]);
    }

    [Fact]
    public void Nothing_to_ship_makes_no_pack()
    {
        _pack.Rebuild([]);

        Assert.False(File.Exists(_pack.File));
    }

    // Windows does not let an open file be replaced.
    [LinuxFact]
    public void Download_in_progress_keeps_its_old_file()
    {
        _pack.Rebuild([Mod(1, "One", "1.0.0", "BepInEx/plugins/a.dll")]);
        var before = File.ReadAllBytes(_pack.File);

        using (var download = _pack.OpenRead()!)
        {
            _pack.Rebuild([Mod(1, "One", "2.0.0", "BepInEx/plugins/a.dll", "BepInEx/plugins/b.dll")]);

            var read = new MemoryStream();
            download.CopyTo(read);
            Assert.Equal(before, read.ToArray());
        }
        Assert.Equal("2.0.0 BepInEx/plugins/b.dll", Zip()["BepInEx/plugins/b.dll"]);
    }

    [Fact]
    public void Pack_code_is_long_and_stable()
    {
        var code = _pack.Code;

        Assert.Matches("^[A-Za-z0-9_-]{43}$", code); // 32 bytes.
        Assert.Equal(code, _pack.Code);
        Assert.Equal(code, new PlayerPack(_paths).Code);
        Assert.NotEqual(code, new PlayerPack(_paths with { DataDir = Path.Combine(_temp, "other") }).Code);

        Assert.True(_pack.IsCode(code));
        Assert.False(_pack.IsCode(code[..^1]));
        Assert.False(_pack.IsCode(""));
        Assert.False(_pack.IsCode(new string('A', 43)));
    }

    [Fact]
    public void Damaged_code_file_gives_a_new_code()
    {
        var file = Path.Combine(_paths.DataDir, "pack", "code");
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        File.WriteAllText(file, "abc");

        var code = _pack.Code;

        Assert.Equal(43, code.Length);
        Assert.Equal(code, File.ReadAllText(file));
    }

    [LinuxFact]
    public void Code_file_is_for_the_manager_only()
    {
        _ = _pack.Code;

        if (OperatingSystem.IsWindows()) return; // For the compiler; LinuxFact skips it there.
        Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite,
            File.GetUnixFileMode(Path.Combine(_paths.DataDir, "pack", "code")));
    }

    [LinuxTheory]
    [InlineData("a.dll")]
    [InlineData("plugins")]
    public void Links_are_not_followed(string linked)
    {
        var mod = Mod(1, "One", "1.0.0", "BepInEx/plugins/a.dll");
        var secret = Directory.CreateDirectory(Path.Combine(_temp, "secret")).FullName;
        File.WriteAllText(Path.Combine(secret, "a.dll"), "secret");
        var plugins = Path.Combine(_paths.ClientFiles(1), "BepInEx", "plugins");
        if (linked == "plugins")
        {
            Directory.Delete(plugins, true);
            Directory.CreateSymbolicLink(plugins, secret);
        }
        else
        {
            File.Delete(Path.Combine(plugins, linked));
            File.CreateSymbolicLink(Path.Combine(plugins, linked), Path.Combine(secret, linked));
        }

        Assert.ThrowsAny<IOException>(() => _pack.Rebuild([mod]));
        Assert.False(File.Exists(_pack.File));
    }
}
