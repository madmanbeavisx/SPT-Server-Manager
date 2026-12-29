using System.Diagnostics;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using Manager.Core;
using Manager.Core.Archives;
using Manager.Core.Mods;

namespace Manager.Tests;

public sealed class ModFilesTests : IDisposable
{
    private readonly string _temp = Directory.CreateTempSubdirectory("modfiles-tests-").FullName;
    private readonly ManagerPaths _paths;
    private readonly ModStore _store;
    private readonly ModFiles _files;
    private readonly List<InstalledMod> _installed = [];

    public ModFilesTests()
    {
        _paths = new ManagerPaths(Path.Combine(_temp, "spt"), Path.Combine(_temp, "data"));
        _store = new ModStore(_paths);
        _files = new ModFiles(_paths, new ModArchive([new ZipArchiveReader()]), _store);
        Directory.CreateDirectory(_paths.UserMods);
    }

    public void Dispose() => Directory.Delete(_temp, true);

    private string Zip(params (string Name, string Content)[] entries)
    {
        var file = Path.Combine(_temp, Guid.NewGuid().ToString("N") + ".zip");
        using var zip = ZipFile.Open(file, ZipArchiveMode.Create);
        foreach (var (name, content) in entries)
        {
            using var writer = new StreamWriter(zip.CreateEntry(name).Open());
            writer.Write(content);
        }
        return file;
    }

    private static InstalledMod Details(int id, string name) => new(id, "guid." + id, name, "1.0.0", id * 10, false, [], [], []);

    // Installs and saves, as the change runner does.
    private InstalledMod Install(int id, params (string Name, string Content)[] entries)
    {
        var mod = _files.Install(Details(id, "Mod " + id), Zip(entries), _installed);
        _installed.RemoveAll(m => m.ModId == id);
        _installed.Add(mod);
        _store.Save(_installed);
        return mod;
    }

    private string Refusal(int id, params (string Name, string Content)[] entries) =>
        Assert.Throws<ModRefusedException>(() => Install(id, entries)).Message;

    private string Server(string path) => Path.Combine(_paths.UserMods, path);

    private string Client(int id, string path) => Path.Combine(_paths.ClientFiles(id), path);

    private void Write(string file, string content)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        File.WriteAllText(file, content);
    }

    private static string Hash(string content) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(content)));

    private string[] AllModFiles() => Directory.GetFiles(_paths.UserMods, "*", SearchOption.AllDirectories)
        .Select(f => Path.GetRelativePath(_paths.UserMods, f).Replace('\\', '/')).Order(StringComparer.Ordinal).ToArray();

    [Fact]
    public void Update_keeps_client_settings_the_admin_changed()
    {
        Install(1, ("BepInEx/plugins/m/a.json", "a1"), ("BepInEx/plugins/m/b.json", "b1"), ("BepInEx/plugins/m/m.dll", "d1"), ("BepInEx/plugins/m/old.json", "o1"));
        foreach (var name in new[] { "a.json", "m.dll", "old.json" }) Write(Client(1, "BepInEx/plugins/m/" + name), "mine");

        for (var update = 2; update < 4; update++)
        {
            Install(1, ("BepInEx/Plugins/m/a.json", "a" + update), ("BepInEx/Plugins/m/b.json", "b" + update), ("BepInEx/Plugins/m/m.dll", "d" + update));
            Assert.Equal("mine", File.ReadAllText(Client(1, "BepInEx/Plugins/m/a.json")));
            Assert.Equal("b" + update, File.ReadAllText(Client(1, "BepInEx/Plugins/m/b.json")));
            Assert.Equal("d" + update, File.ReadAllText(Client(1, "BepInEx/Plugins/m/m.dll")));
            Assert.False(File.Exists(Client(1, "BepInEx/Plugins/m/old.json")));
        }
    }

    private void AssertNoStaging()
    {
        var staging = Path.Combine(_paths.DataDir, "staging");
        Assert.True(!Directory.Exists(staging) || Directory.GetFileSystemEntries(staging).Length == 0);
    }

    [Fact]
    public void Install_records_every_file_with_its_hash()
    {
        var mod = Install(1,
            ("user/mods/a/a.dll", "dll"),
            ("user/mods/a/db/items.json", "items"),
            ("BepInEx/plugins/c.dll", "client"),
            ("readme.txt", "not installed"));

        Assert.Equal([new("a/a.dll", Hash("dll")), new("a/db/items.json", Hash("items"))], mod.ServerFiles.OrderBy(f => f.Path));
        Assert.Equal([new InstalledFile("BepInEx/plugins/c.dll", Hash("client"))], mod.ClientFiles);
        Assert.Equal(["a/a.dll", "a/db/items.json"], AllModFiles());
        Assert.Equal("items", File.ReadAllText(Server("a/db/items.json")));
        Assert.Equal("client", File.ReadAllText(Client(1, "BepInEx/plugins/c.dll")));
        Assert.Equal((1, "Mod 1"), (mod.ModId, mod.Name));
        AssertNoStaging();
    }

    [Fact]
    public void An_addon_may_bring_the_same_licence_as_its_mod()
    {
        const string folder = "BepInEx/plugins/UseItemsAnywhere/";
        var main = Install(1, (folder + "LICENSE", "main"), (folder + "UseItemsAnywhere.dll", "main"));

        var addon = Install(2, (folder + "license", "addon"), (folder + "UseItemsAnywhereFika.dll", "addon"));

        // The first one stays, so that no path is in the player pack twice.
        Assert.Equal([folder + "UseItemsAnywhereFika.dll"], addon.ClientFiles.Select(f => f.Path));
        Assert.Equal("main", File.ReadAllText(Client(1, folder + "LICENSE")));
        Assert.Equal([folder + "UseItemsAnywhereFika.dll"], Install(2, (folder + "LICENSE", "2"), (folder + "UseItemsAnywhereFika.dll", "2")).ClientFiles.Select(f => f.Path));
        Assert.Equal(main.ClientFiles.Count, Install(1, (folder + "LICENSE", "3"), (folder + "UseItemsAnywhere.dll", "3")).ClientFiles.Count);
    }

    [Fact]
    public void A_shared_server_readme_stays_as_the_first_mod_shipped_it()
    {
        Install(1, ("user/mods/a/README.md", "first"), ("user/mods/a/a.dll", "a"));

        var addon = Install(2, ("user/mods/a/README.md", "second"), ("user/mods/a/b.dll", "b"));
        Assert.Equal("first", File.ReadAllText(Server("a/README.md")));

        _files.Remove(addon);
        Assert.Equal(["a/README.md", "a/a.dll"], AllModFiles());
    }

    [Theory]
    [InlineData("a.dll")]
    [InlineData("config.json")]
    [InlineData("license.json")]
    [InlineData("license.dll")]
    [InlineData("notes.txt")]
    public void Other_files_of_another_mod_are_still_refused(string name)
    {
        Install(1, ("BepInEx/plugins/a/" + name, "1"));

        Assert.Equal($"Mod 1 already has the file BepInEx/plugins/a/{name}.",
            Refusal(2, ("BepInEx/plugins/a/" + name, "1"), ("BepInEx/plugins/a/b.dll", "b")));
    }

    [Fact]
    public void A_licence_where_another_mod_has_a_folder_is_refused()
    {
        Install(1, ("BepInEx/plugins/a/LICENSE/MIT.txt", "1"));

        Assert.Contains("already has the file", Refusal(2, ("BepInEx/plugins/a/LICENSE", "2"), ("BepInEx/plugins/a/b.dll", "b")));
    }

    [Fact]
    public void Update_removes_files_the_new_version_dropped()
    {
        Install(1, ("user/mods/a/old.dll", "old"), ("user/mods/a/db/x.json", "x"), ("user/mods/a/a.dll", "1"),
            ("BepInEx/plugins/old-client.dll", "old"));

        var mod = Install(1, ("user/mods/a/a.dll", "2"), ("BepInEx/plugins/new-client.dll", "new"));

        Assert.Equal(["a/a.dll"], AllModFiles());
        Assert.False(Directory.Exists(Server("a/db")));
        Assert.Equal("2", File.ReadAllText(Server("a/a.dll")));
        Assert.False(File.Exists(Client(1, "BepInEx/plugins/old-client.dll")));
        Assert.True(File.Exists(Client(1, "BepInEx/plugins/new-client.dll")));
        Assert.Equal(["a/a.dll"], mod.ServerFiles.Select(f => f.Path));
    }

    [Fact]
    public void Update_keeps_files_the_admin_changed()
    {
        Install(1, ("user/mods/a/config.json", "shipped 1"), ("user/mods/a/extra.json", "extra"),
            ("user/mods/a/a.dll", "1"), ("user/mods/a/plain.json", "plain 1"), ("BepInEx/config/c.cfg", "client 1"));
        File.WriteAllText(Server("a/config.json"), "mine");
        File.WriteAllText(Server("a/extra.json"), "my extra");
        File.WriteAllText(Server("a/a.dll"), "edited dll");
        File.WriteAllText(Client(1, "BepInEx/config/c.cfg"), "edited client");

        var mod = Install(1, ("user/mods/a/config.json", "shipped 2"), ("user/mods/a/a.dll", "2"),
            ("user/mods/a/plain.json", "plain 2"), ("BepInEx/config/c.cfg", "client 2"));

        Assert.Equal("mine", File.ReadAllText(Server("a/config.json")));
        Assert.Equal("my extra", File.ReadAllText(Server("a/extra.json")));
        Assert.Equal("2", File.ReadAllText(Server("a/a.dll")));
        Assert.Equal("plain 2", File.ReadAllText(Server("a/plain.json")));
        Assert.Equal("edited client", File.ReadAllText(Client(1, "BepInEx/config/c.cfg")));
        Assert.Equal(Hash("shipped 2"), mod.ServerFiles.Single(f => f.Path == "a/config.json").Sha256);

        Install(1, ("user/mods/a/config.json", "shipped 3"), ("user/mods/a/a.dll", "3"));

        Assert.Equal("mine", File.ReadAllText(Server("a/config.json")));
    }

    [Fact]
    public void Update_keeps_files_the_mod_created()
    {
        Install(1, ("user/mods/a/a.dll", "1"));
        Write(Server("a/cache/state.json"), "state");
        Write(Server("a/settings.json"), "generated");

        Install(1, ("user/mods/a/a.dll", "2"), ("user/mods/a/settings.json", "default"));

        Assert.Equal("state", File.ReadAllText(Server("a/cache/state.json")));
        Assert.Equal("generated", File.ReadAllText(Server("a/settings.json")));
    }

    [Theory]
    [InlineData("user/mods/a/x.json", "user/mods/A/X.json")]
    [InlineData("BepInEx/plugins/x.dll", "BepInEx/Plugins/X.dll")]
    [InlineData("user/mods/a/x", "user/mods/a/x/y.json")]
    [InlineData("user/mods/a/x/y.json", "user/mods/a/x")]
    public void Same_file_from_two_mods_is_refused(string first, string second)
    {
        Install(1, (first, "one"));
        var before = AllModFiles();

        Assert.Contains("Mod 1", Refusal(2, ("user/mods/b/b.dll", "b"), (second, "two"), ("BepInEx/plugins/b.dll", "b")));

        Assert.Equal(before, AllModFiles());
        Assert.False(Directory.Exists(Server("b")));
        Assert.False(Directory.Exists(_paths.ClientFiles(2)));
        AssertNoStaging();
    }

    [Fact]
    public void A_refused_archive_leaves_nothing_behind()
    {
        Assert.Throws<ModRefusedException>(() => Install(1, ("readme.txt", "no mod")));

        Assert.Empty(AllModFiles());
        AssertNoStaging();
    }

    [Fact]
    public void Update_can_turn_a_folder_of_dropped_files_into_a_file()
    {
        Install(1, ("user/mods/a/x/y.json", "y"));

        Install(1, ("user/mods/a/x", "x"));

        Assert.Equal("x", File.ReadAllText(Server("a/x")));
    }

    [Theory]
    [InlineData("user/mods/a/x", "a/x/made-by-mod.json")]
    [InlineData("user/mods/a/x/y.json", "a/x")]
    public void Update_is_refused_before_any_change_when_something_is_in_the_way(string incoming, string existing)
    {
        Install(1, ("user/mods/a/a.dll", "1"), ("user/mods/a/old.dll", "old"));
        Write(Server(existing), "made by the mod");

        Assert.Contains("in the way", Refusal(1, ("user/mods/a/a.dll", "2"), (incoming, "new")));

        Assert.Equal("1", File.ReadAllText(Server("a/a.dll")));
        Assert.True(File.Exists(Server("a/old.dll")));
        Assert.Equal("made by the mod", File.ReadAllText(Server(existing)));
    }

    [Fact]
    public void One_spelling_per_folder_and_the_new_archive_wins()
    {
        var first = Install(1, ("user/mods/MyMod/a.dll", "1"), ("user/mods/mymod/b.json", "b"),
            ("user/mods/MyMod/config.json", "c"), ("BepInEx/Plugins/a.dll", "a"), ("BepInEx/plugins/b.dll", "b"));
        File.WriteAllText(Server("MyMod/config.json"), "mine");

        Assert.Equal(["MyMod/a.dll", "MyMod/b.json", "MyMod/config.json"], Paths(first.ServerFiles));
        Assert.Equal(["BepInEx/Plugins/a.dll", "BepInEx/Plugins/b.dll"], Paths(first.ClientFiles));

        var second = Install(1, ("user/mods/MYMOD/A.dll", "2"), ("user/mods/mymod/Config.json", "c2"));
        var other = Install(2, ("user/mods/myMod/other.json", "o"));

        Assert.Equal(["MYMOD/A.dll", "MYMOD/Config.json"], Paths(second.ServerFiles));
        Assert.Equal(["MYMOD/other.json"], Paths(other.ServerFiles));
        Assert.Equal(["MYMOD/A.dll", "MYMOD/Config.json", "MYMOD/other.json"], AllModFiles());
        Assert.Single(Directory.GetDirectories(_paths.UserMods));
        Assert.Equal("2", File.ReadAllText(Server("MYMOD/A.dll")));
        Assert.Equal("mine", File.ReadAllText(Server("MYMOD/Config.json")));
    }

    [Fact]
    public void Update_renames_files_that_changed_only_in_case()
    {
        Install(1, ("user/mods/a/Items.json", "items 1"), ("user/mods/a/Config.json", "config 1"),
            ("user/mods/a/Mod.dll", "dll 1"), ("BepInEx/plugins/Client.dll", "c"));
        File.WriteAllText(Server("a/Config.json"), "mine");
        File.WriteAllText(Server("a/Mod.dll"), "edited dll");

        var mod = Install(1, ("user/mods/a/items.json", "items 2"), ("user/mods/a/config.json", "config 2"),
            ("user/mods/a/mod.dll", "dll 2"), ("BepInEx/plugins/client.dll", "c"));

        Assert.Equal(["a/config.json", "a/items.json", "a/mod.dll"], AllModFiles());
        Assert.Equal(["a/config.json", "a/items.json", "a/mod.dll"], Paths(mod.ServerFiles));
        Assert.Equal("items 2", File.ReadAllText(Server("a/items.json")));
        Assert.Equal("mine", File.ReadAllText(Server("a/config.json")));
        Assert.Equal("dll 2", File.ReadAllText(Server("a/mod.dll")));
        Assert.Equal(Hash("config 2"), mod.ServerFiles.Single(f => f.Path == "a/config.json").Sha256);
        Assert.Equal(["BepInEx/plugins/client.dll"], Paths(mod.ClientFiles));
        Assert.Equal("client.dll", Path.GetFileName(Assert.Single(Directory.GetFiles(Client(1, "BepInEx/plugins")))));
    }

    [Fact]
    public void Update_renames_folders_and_their_other_files_move_with_them()
    {
        Install(1, ("user/mods/MyMod/DB/x.json", "x"), ("user/mods/MyMod/a.dll", "1"));
        Write(Server("MyMod/DB/made.json"), "made");
        Write(Server("MyMod/Cache/c.json"), "cache");

        var mod = Install(1, ("user/mods/mymod/db/x.json", "x2"), ("user/mods/mymod/a.dll", "2"));

        Assert.Equal(["mymod/Cache/c.json", "mymod/a.dll", "mymod/db/made.json", "mymod/db/x.json"], AllModFiles());
        Assert.Equal(["mymod/a.dll", "mymod/db/x.json"], Paths(mod.ServerFiles));
        Assert.Equal("made", File.ReadAllText(Server("mymod/db/made.json")));
    }

    [Fact]
    public void A_shared_folder_keeps_its_spelling()
    {
        Install(1, ("user/mods/Shared/DB/a.json", "a"), ("user/mods/Shared/Both/a2.json", "a2"),
            ("user/mods/Shared/One.json", "one"));
        var other = Install(2, ("user/mods/Shared/Both/b.json", "b"));
        Write(Server("Shared/DB/made.json"), "made");

        var mod = Install(1, ("user/mods/shared/db/A.json", "a"), ("user/mods/shared/both/A2.json", "a2"),
            ("user/mods/shared/one.json", "one"));

        string[] expected = ["Shared/Both/A2.json", "Shared/db/A.json", "Shared/one.json"];
        Assert.Equal(expected, Paths(mod.ServerFiles));
        Assert.Equal([.. expected.Append("Shared/Both/b.json").Append("Shared/db/made.json").Order(StringComparer.Ordinal)],
            AllModFiles());

        _files.Remove(other);

        Assert.False(File.Exists(Server("Shared/Both/b.json")));
    }

    [Fact]
    public void A_link_is_refused_before_anything_is_renamed()
    {
        var outside = Directory.CreateDirectory(Path.Combine(_temp, "outside")).FullName;
        Install(1, ("user/mods/a/db/x.json", "x"), ("user/mods/a/y.json", "y"));
        Directory.Delete(Server("a/db"), true);
        LinkFolder(Server("a/db"), outside);

        Assert.Contains("link", Refusal(1, ("user/mods/A/Y.json", "y"), ("user/mods/A/DB/x.json", "x")));

        Assert.Equal("a", Path.GetFileName(Assert.Single(Directory.GetDirectories(_paths.UserMods))));
        Assert.True(File.Exists(Server("a/y.json")));
        Assert.Empty(Directory.GetFileSystemEntries(outside));
    }

    [LinuxFact]
    public void The_exact_new_spelling_wins_over_another_one_next_to_it()
    {
        Install(1, ("user/mods/a/Items.json", "items"), ("user/mods/a/Kept.json", "kept"),
            ("user/mods/a/DB/x.json", "x"));
        File.WriteAllText(Server("a/Kept.json"), "edited");
        Write(Server("a/items.json"), "other items");
        Write(Server("a/kept.json"), "other kept");
        Write(Server("a/db/made.json"), "made");

        var mod = Install(1, ("user/mods/a/items.json", "items 2"), ("user/mods/a/kept.json", "kept 2"),
            ("user/mods/a/db/x.json", "x2"));

        Assert.Equal(["a/Kept.json", "a/db/made.json", "a/db/x.json", "a/items.json", "a/kept.json"], AllModFiles());
        Assert.False(Directory.Exists(Server("a/DB")));
        Assert.Equal("other items", File.ReadAllText(Server("a/items.json")));
        Assert.Equal("other kept", File.ReadAllText(Server("a/kept.json")));
        Assert.Equal("edited", File.ReadAllText(Server("a/Kept.json")));
        Assert.Equal(["a/db/x.json", "a/items.json", "a/kept.json"], Paths(mod.ServerFiles));
    }

    [LinuxTheory]
    [InlineData("a/x.json", "user/mods/a/x.json")]
    [InlineData("a/x.json", "user/mods/a/new.json")]
    [InlineData("a/x.json", "user/mods/a/X.json")]
    [InlineData("a/new.json", "user/mods/a/new.json")]
    public void A_named_pipe_is_refused_without_opening_it(string pipe, string incoming)
    {
        Install(1, ("user/mods/a/x.json", "x"), ("user/mods/a/a.dll", "1"));
        MakePipe(Server(pipe));

        var message = WithinTenSeconds(() => Refusal(1, ("user/mods/a/a.dll", "2"), (incoming, "new")));

        Assert.Contains("not a normal file", message);
        Assert.Equal("1", File.ReadAllText(Server("a/a.dll")));
    }

    [LinuxTheory]
    [InlineData(false)]
    [InlineData(true)]
    public void Remove_deletes_a_named_pipe_without_opening_it(bool shared)
    {
        var mod = Install(1, ("user/mods/a/x.json", "x"));
        if (shared) Install(2, ("user/mods/a/b.json", "b"));
        MakePipe(Server("a/x.json"));

        WithinTenSeconds(() =>
        {
            _files.Remove(mod);
            return true;
        });

        Assert.Equal(shared ? ["a/b.json"] : [], AllModFiles());
    }

    private static void MakePipe(string path)
    {
        File.Delete(path);
        using var mkfifo = Process.Start("mkfifo", [path]);
        mkfifo.WaitForExit();
        Assert.Equal(0, mkfifo.ExitCode);
    }

    // Opening a pipe blocks for good, so a failure must not hang the run.
    private static T WithinTenSeconds<T>(Func<T> action)
    {
        var task = Task.Run(action);
        Assert.True(task.Wait(TimeSpan.FromSeconds(10)), "Timed out: the pipe was opened.");
        return task.Result;
    }

    private static string[] Paths(IReadOnlyList<InstalledFile> files) =>
        files.Select(f => f.Path).Order(StringComparer.Ordinal).ToArray();

    [Fact]
    public void Remove_deletes_the_mods_files_and_empty_folders()
    {
        var a = Install(1, ("user/mods/a/db/a.json", "a"), ("user/mods/a2/a2.dll", "a2"), ("BepInEx/plugins/a.dll", "a"));
        Install(2, ("user/mods/b/b.dll", "b"), ("BepInEx/plugins/b.dll", "b"));
        Write(Server("a/logs/made-by-mod.txt"), "log");

        _files.Remove(a);

        Assert.Equal(["b/b.dll"], AllModFiles());
        Assert.False(Directory.Exists(Server("a")));
        Assert.False(Directory.Exists(Server("a2")));
        Assert.False(Directory.Exists(_paths.ClientFiles(1)));
        Assert.True(File.Exists(Client(2, "BepInEx/plugins/b.dll")));
    }

    [Fact]
    public void Remove_from_a_shared_folder_deletes_only_its_own_files()
    {
        var a = Install(1, ("user/mods/shared/db/a.json", "a"), ("user/mods/shared/a.dll", "a"));
        var b = Install(2, ("user/mods/shared/b.dll", "b"));
        Write(Server("shared/made-by-mod.txt"), "log");

        _files.Remove(a);

        Assert.Equal(["shared/b.dll", "shared/made-by-mod.txt"], AllModFiles());
        Assert.False(Directory.Exists(Server("shared/db")));

        _installed.Remove(a);
        _store.Save(_installed);
        _files.Remove(b);

        Assert.False(Directory.Exists(Server("shared")));
    }

    [Fact]
    public void Folder_added_by_hand_is_listed_and_never_overwritten()
    {
        Write(Server("Hand/hand.dll"), "hand");
        Install(1, ("user/mods/a/a.dll", "a"));

        Assert.Equal(["Hand"], _files.AddedByHand(_installed));
        Assert.Contains("Hand", Refusal(2, ("user/mods/hand/new.dll", "new"), ("user/mods/b/b.dll", "b")));
        Assert.Equal(["Hand/hand.dll", "a/a.dll"], AllModFiles());
    }

    [Fact]
    public void A_twin_folder_that_differs_only_in_case_is_added_by_hand()
    {
        var mod = Install(1, ("user/mods/MyMod/a.dll", "a"));
        Write(Server("mymod/hand.txt"), "hand");
        if (Directory.GetDirectories(_paths.UserMods).Length == 1) return; // Windows: they are one folder.

        Assert.Equal(["mymod"], _files.AddedByHand(_installed));

        _files.Remove(mod);

        Assert.Equal(["mymod/hand.txt"], AllModFiles());
    }

    [Theory]
    [InlineData("../outside/x.dll")]
    [InlineData("a/../../outside/x.dll")]
    [InlineData("..")]
    [InlineData("a")]
    public void Recorded_paths_that_leave_their_folder_are_left_alone(string path)
    {
        var outside = Path.Combine(_paths.SptDir, "user", "outside", "x.dll");
        Write(outside, "keep");
        Write(Server("a/keep.txt"), "keep");
        var bad = Details(1, "Bad") with { ServerFiles = [new(path, Hash("keep"))], ClientFiles = [new(path, Hash("keep"))] };
        var other = Details(2, "Other") with { ServerFiles = [new("a/other.json", "")] };
        _installed.AddRange([bad, other]);
        _store.Save(_installed);

        _files.Remove(bad);
        Install(1, ("user/mods/b/b.dll", "b"));

        Assert.Equal("keep", File.ReadAllText(outside));
        Assert.Equal("keep", File.ReadAllText(Server("a/keep.txt")));
    }

    [Fact]
    public void Install_never_writes_through_a_linked_folder()
    {
        var outside = Directory.CreateDirectory(Path.Combine(_temp, "outside")).FullName;
        Install(1, ("user/mods/a/a.dll", "1"));
        LinkFolder(Server("a/db"), outside);

        Assert.Contains("link", Refusal(1, ("user/mods/a/a.dll", "2"), ("user/mods/a/db/x.json", "x")));

        Assert.Empty(Directory.GetFileSystemEntries(outside));
        Assert.Equal("1", File.ReadAllText(Server("a/a.dll")));
        AssertNoStaging();
    }

    [Fact]
    public void Update_never_deletes_through_a_link()
    {
        var outside = Directory.CreateDirectory(Path.Combine(_temp, "outside")).FullName;
        Write(Path.Combine(outside, "x.json"), "x");
        Install(1, ("user/mods/a/db/x.json", "x"), ("user/mods/a/a.dll", "1"));
        Directory.Delete(Server("a/db"), true);
        LinkFolder(Server("a/db"), outside);

        Assert.Contains("link", Refusal(1, ("user/mods/a/a.dll", "2")));

        Assert.Equal("x", File.ReadAllText(Path.Combine(outside, "x.json")));
    }

    [Fact]
    public void Install_never_writes_through_a_linked_file()
    {
        var outside = Path.Combine(_temp, "outside.json");
        Write(outside, "keep");
        Install(2, ("user/mods/a/other.json", "o"));
        // Windows may not allow links to files. Linux does.
        if (!TryLinkFile(Server("a/x.json"), outside)) return;

        Assert.Contains("link", Refusal(1, ("user/mods/a/x.json", "x")));
        Assert.Equal("keep", File.ReadAllText(outside));
    }

    [Theory]
    [InlineData("a")]
    [InlineData("a/db")]
    public void Remove_deletes_a_link_and_not_its_target(string link)
    {
        var outside = Directory.CreateDirectory(Path.Combine(_temp, "outside")).FullName;
        Write(Path.Combine(outside, "x.json"), "x");
        var mod = Install(1, ("user/mods/a/db/x.json", "x"));
        Directory.Delete(Server(link), true);
        LinkFolder(Server(link), outside);

        _files.Remove(mod);

        Assert.Empty(Directory.GetFileSystemEntries(_paths.UserMods));
        Assert.Equal("x", File.ReadAllText(Path.Combine(outside, "x.json")));
    }

    [Theory]
    [InlineData("shared/db")]
    [InlineData("shared/db/a.json")]
    public void Remove_from_a_shared_folder_never_follows_a_link(string link)
    {
        var outside = Directory.CreateDirectory(Path.Combine(_temp, "outside")).FullName;
        Write(Path.Combine(outside, "a.json"), "a");
        var mod = Install(1, ("user/mods/shared/db/a.json", "a"));
        Install(2, ("user/mods/shared/b.dll", "b"));
        if (link.EndsWith(".json"))
        {
            File.Delete(Server(link));
            if (!TryLinkFile(Server(link), Path.Combine(outside, "a.json"))) return;
        }
        else
        {
            Directory.Delete(Server(link), true);
            LinkFolder(Server(link), outside);
        }

        _files.Remove(mod);

        Assert.Equal(["shared/b.dll"], AllModFiles());
        Assert.False(Directory.Exists(Server("shared/db")));
        Assert.Equal("a", File.ReadAllText(Path.Combine(outside, "a.json")));
    }

    [Fact]
    public void Store_saves_and_loads_the_list()
    {
        Assert.Empty(_store.Load());
        var mod = Details(1, "A") with { DependsOn = [2], BuiltIn = true, ServerFiles = [new("a/a.dll", "h")] };

        _store.Save([mod]);
        _store.Save([mod]);
        var loaded = Assert.Single(new ModStore(_paths).Load());

        Assert.Equal((mod.ModId, mod.Guid, mod.Name, mod.Version, mod.VersionId, mod.BuiltIn),
            (loaded.ModId, loaded.Guid, loaded.Name, loaded.Version, loaded.VersionId, loaded.BuiltIn));
        Assert.Equal(mod.DependsOn, loaded.DependsOn);
        Assert.Equal(mod.ServerFiles, loaded.ServerFiles);
        Assert.Empty(loaded.ClientFiles);
        Assert.Equal(["mods.json"], Directory.GetFiles(_paths.DataDir).Select(Path.GetFileName));
    }

    [Theory]
    [InlineData("")]
    [InlineData("[{\"ModId\":1")]
    [InlineData("null")]
    [InlineData("[null]")]
    [InlineData("[{}]")]
    [InlineData("[{\"ModId\":1,\"Guid\":\"g\",\"Name\":\"n\",\"Version\":\"1\",\"VersionId\":1,\"BuiltIn\":false,\"DependsOn\":[],\"ServerFiles\":[null],\"ClientFiles\":[]}]")]
    [InlineData("[{\"ModId\":1,\"Guid\":\"g\",\"Name\":\"n\",\"Version\":\"1\",\"VersionId\":1,\"BuiltIn\":false,\"DependsOn\":[],\"ServerFiles\":[],\"ClientFiles\":null}]")]
    public void Unreadable_store_is_an_error(string json)
    {
        Write(_paths.ModsJson, json);

        var error = Assert.Throws<InvalidDataException>(() => _store.Load());

        Assert.Equal("The list of installed mods (mods.json) cannot be read.", error.Message);
    }

    // A symbolic link, or a junction where Windows does not allow those.
    internal static void LinkFolder(string link, string target)
    {
        try
        {
            Directory.CreateSymbolicLink(link, target);
        }
        catch (IOException) when (OperatingSystem.IsWindows())
        {
            using var mklink = Process.Start(new ProcessStartInfo("cmd", ["/c", "mklink", "/J",
                Path.GetFullPath(link), target]) { RedirectStandardOutput = true })!;
            mklink.WaitForExit();
            Assert.Equal(0, mklink.ExitCode);
        }
    }

    private static bool TryLinkFile(string link, string target)
    {
        try
        {
            File.CreateSymbolicLink(link, target);
            return true;
        }
        catch (IOException) when (OperatingSystem.IsWindows())
        {
            return false;
        }
    }
}

public sealed class LinuxFactAttribute : FactAttribute
{
    public LinuxFactAttribute() => Skip = OperatingSystem.IsLinux() ? null : "Needs Linux.";
}

public sealed class WindowsFactAttribute : FactAttribute
{
    public WindowsFactAttribute() => Skip = OperatingSystem.IsWindows() ? null : "Needs Windows.";
}

public sealed class LinuxTheoryAttribute : TheoryAttribute
{
    public LinuxTheoryAttribute() => Skip = OperatingSystem.IsLinux() ? null : "Needs Linux.";
}
