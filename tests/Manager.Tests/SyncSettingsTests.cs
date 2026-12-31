using Manager.Core;
using Manager.Core.Files;
using Manager.Core.Mods;
using Manager.Core.NarcoNet;

namespace Manager.Tests;

public sealed class SyncSettingsTests : IDisposable
{
    private const string Map = "BepInEx/plugins/map";
    private const string Loot = "BepInEx/plugins/Loot.dll";

    private const string Small = """
        # Mine
        syncPaths:
          - BepInEx/plugins   # everything
          - BepInEx/patchers

        exclusions:
          # Logs
          - "**/*.log"

        profiles:
          headless:
            exclusions:
              add:
                - BepInEx/plugins/hud
        """;

    private static readonly string Default =
        File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Fixtures", "narconet-config.yaml")).ReplaceLineEndings("\n");

    private readonly string _temp = Directory.CreateTempSubdirectory("sync-tests-").FullName;
    private readonly ManagerPaths _paths;
    private readonly SyncSettings _settings;

    public SyncSettingsTests()
    {
        _paths = new ManagerPaths(Path.Combine(_temp, "spt"), Path.Combine(_temp, "data")) { ServedClient = Path.Combine(_temp, "BepInEx") };
        Directory.CreateDirectory(_paths.DataDir);
        var store = new ModStore(_paths);
        store.Save(
        [
            Mod(1, "Map", "BepInEx/plugins/Map/map.dll", "BepInEx/config/map.cfg"),
            Mod(2, "Loot", "BepInEx/plugins/Loot.dll", "BepInEx/patchers/loot-patch.dll"),
            Mod(3, "HUD", "BepInEx/plugins/hud/hud.dll"),
            Mod(4, "Fika", "BepInEx/plugins/Fika/Fika.Core.dll") with { BuiltIn = true },
            Mod(5, "NarcoNet", "BepInEx/plugins/MadManBeavis-NarcoNet/NarcoNet.dll"),
            Mod(6, "Server only"),
        ]);
        foreach (var file in new[] { "plugins/map/map.dll", "plugins/Loot.dll", "patchers/loot-patch.dll", "config/map.cfg", "config/other.cfg" })
            Write(Path.Combine(_paths.ServedClient!, file));
        Write(Path.Combine(_paths.UserMods, "some-mod", "config.json"));
        _settings = new SyncSettings(_paths, store);
    }

    public void Dispose() => Directory.Delete(_temp, true);

    private static InstalledMod Mod(int id, string name, params string[] files) =>
        new(id, "g" + id, name, "1", 1, false, [], [], files.Select(file => new InstalledFile(file, "hash")).ToList());

    private static void Write(string file)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        File.WriteAllText(file, "x");
    }

    private SyncModView View(string text, string name) => _settings.View(text).Mods.Single(mod => mod.Name == name);

    /// <summary>The lines that a change added (+) and took away (-).</summary>
    private static string[] Difference(string before, string after)
    {
        var (old, now) = (before.ReplaceLineEndings("\n").Split('\n').ToList(), after.Split('\n').ToList());
        while (old.Count > 0 && now.Count > 0 && old[0] == now[0]) (old, now) = (old[1..], now[1..]);
        while (old.Count > 0 && now.Count > 0 && old[^1] == now[^1]) (old, now) = (old[..^1], now[..^1]);
        return [.. old.Select(line => "-" + line), .. now.Select(line => "+" + line)];
    }

    [Fact]
    public void Client_mods_are_listed_with_who_gets_them()
    {
        var view = _settings.View(Small);
        Assert.Equal(["Fika", "HUD", "Loot", "Map"], view.Mods.Select(mod => mod.Name));
        Assert.All(view.Mods, mod => Assert.Equal(Sending.Everyone, mod.Sending));
        Assert.Equal([Map], View(Small, "Map").Paths); // Spelled as on the disk, and without its settings file.
        Assert.Equal(["BepInEx/patchers/loot-patch.dll", Loot], View(Small, "Loot").Paths);
        Assert.False(View(Small, "HUD").Headless);
        Assert.Null(View(Small, "HUD").HeadlessLock);
        Assert.NotNull(View(Small, "Fika").SendingLock);
        Assert.Equal(["BepInEx/plugins", "BepInEx/patchers"], view.Send.Select(entry => entry.Path));
        Assert.All(view.Send, entry => Assert.NotNull(entry.Lock));
        Assert.Equal(["**/*.log"], view.Never.Select(entry => entry.Path));
        Assert.Empty(view.Headless); // The list of mods shows it.
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Only_the_lines_of_a_change_differ_and_changing_back_gives_the_same_text(bool shipped)
    {
        var text = shipped ? Default : Small.ReplaceLineEndings("\n");

        var never = _settings.Change(text, new SetSending(Map, Sending.Never));
        Assert.Equal([$"+  - \"{Map}\""], Difference(text, never));
        Assert.Equal((Sending.Never, null), (View(never, "Map").Sending, View(never, "Map").SendingLock));
        Assert.DoesNotContain(_settings.View(never).Never, entry => entry.Path == Map);
        Assert.Equal(text, _settings.Change(never, new SetSending(Map, Sending.Everyone)));

        var choice = _settings.Change(never, new SetSending(Map, Sending.Choice));
        Assert.Equal(["+  - name: \"Map\"", $"+    path: \"{Map}\"", "+    enabled: true", "+    optional: true"], Difference(text, choice));
        Assert.Equal(Sending.Choice, View(choice, "Map").Sending);
        Assert.Equal(never, _settings.Change(choice, new SetSending(Map, Sending.Never)));
        Assert.Equal(text, _settings.Change(choice, new SetSending(Map, Sending.Everyone)));
    }

    [Fact]
    public void The_shipped_settings_can_be_read_and_changed()
    {
        var view = _settings.View(Default);
        Assert.Equal(Sending.Everyone, View(Default, "Map").Sending);
        Assert.Equal("players choose, off at first", view.Send.Single(entry => entry.Path == "SPT_Runtime/user/mods").Note);
        Assert.NotNull(view.Never.Single(entry => entry.Path == "BepInEx/plugins/sptushonka").Lock);
        Assert.NotNull(view.Never.Single(entry => entry.Path == "BepInEx/plugins/Fika/Fika.Headless*").Lock);
        Assert.NotNull(view.Never.Single(entry => entry.Path.EndsWith("NarcoNet-Server/data")).Lock); // Set for one path.
        Assert.Null(view.Never.Single(entry => entry.Path == "**/*.tmp").Lock);

        // Every entry that may go can go, and takes nothing else with it.
        foreach (var (list, entries) in new[] { (SyncList.Send, view.Send), (SyncList.Never, view.Never), (SyncList.Headless, view.Headless) })
        foreach (var entry in entries.Where(entry => entry.Lock is null))
        {
            var after = _settings.Change(Default, new RemovePath(list, entry.Path));
            // A path can be there twice, so more than one line may go.
            var left = new Queue<string>(after.Split('\n'));
            var gone = Default.Split('\n').Where(line => left.Count == 0 || line != left.Peek() || left.Dequeue() is null).ToList();
            Assert.Empty(left);
            if (list != SyncList.Send) Assert.All(gone, line => Assert.StartsWith("- ", line.TrimStart()));
            Assert.Equal(view.Send.Count + view.Never.Count + view.Headless.Count - 1 - (list == SyncList.Send ? 2 : 0), Count(_settings.View(after)));
        }

        static int Count(SyncView v) => v.Send.Count + v.Never.Count + v.Headless.Count;
    }

    [Fact]
    public void A_mod_can_be_kept_from_headless_clients()
    {
        var off = _settings.Change(Small, new SetHeadless(Map, false));
        Assert.Equal([$"+        - \"{Map}\""], Difference(Small, off));
        Assert.False(View(off, "Map").Headless);
        Assert.Equal(Sending.Everyone, View(off, "Map").Sending);
        Assert.Equal(Small.ReplaceLineEndings("\n"), _settings.Change(off, new SetHeadless(Map, true)));
        Assert.True(View(_settings.Change(Small, new SetHeadless("BepInEx/plugins/hud", true)), "HUD").Headless);
    }

    [Theory]
    [InlineData("", "+profiles:|+  headless:|+    exclusions:|+      add:|+        - \"{0}\"")]
    [InlineData("profiles:\n", "+  headless:|+    exclusions:|+      add:|+        - \"{0}\"")]
    [InlineData("profiles: {} # none\n", "-profiles: {{}} # none|+profiles: # none|+  headless:|+    exclusions:|+      add:|+        - \"{0}\"")]
    [InlineData("profiles:\n  Headless:\n    exclusions:\n      add: []\n", "-      add: []|+      add:|+        - \"{0}\"")]
    [InlineData("profiles:\n  other:\n    exclusions:\n      add: [a/b]\n", "+  headless:|+    exclusions:|+      add:|+        - \"{0}\"")]
    public void Missing_parts_are_added(string profiles, string added)
    {
        var text = "syncPaths:\n- BepInEx/plugins\n" + profiles;
        var after = _settings.Change(text, new SetHeadless(Map, false));
        Assert.Equal(string.Format(added, Map).Split('|'), Difference(text, after));
        Assert.False(View(after, "Map").Headless);
    }

    [Fact]
    public void Patterns_that_hold_a_mod_back_are_named()
    {
        var text = Small.Replace("\"**/*.log\"", "BepInEx/Plugins/m*").Replace("plugins/hud", "plugins/L*");
        Assert.Equal(Sending.Never, View(text, "Map").Sending);
        Assert.Contains("BepInEx/Plugins/m*", View(text, "Map").SendingLock);
        Assert.Contains("BepInEx/plugins/L*", View(text, "Loot").HeadlessLock);
        Assert.Throws<FileRefusedException>(() => _settings.Change(text, new SetSending(Map, Sending.Everyone)));
        Assert.Throws<FileRefusedException>(() => _settings.Change(text, new SetHeadless(View(text, "Loot").Id, true)));
    }

    [Fact]
    public void A_mod_with_settings_of_its_own_is_left_alone()
    {
        var text = Small.Replace("  - BepInEx/patchers", "  - path: BepInEx/plugins/map\n    enabled: false\n    silent: true\n  - BepInEx/patchers");
        Assert.Equal(Sending.Choice, View(text, "Map").Sending);
        Assert.Contains("Edit files", View(text, "Map").SendingLock);
    }

    [Fact]
    public void Files_and_patterns_can_be_added()
    {
        var text = _settings.Change(Small, new AddPaths(SyncList.Send, ["BepInEx/config/map.cfg", "SPT_Runtime/user/mods/some-mod"]));
        Assert.Equal(["+  - \"BepInEx/config/map.cfg\"", "+  - \"SPT_Runtime/user/mods/some-mod\""], Difference(Small, text));
        text = _settings.Change(text, new AddPaths(SyncList.Never, ["**/*.tmp", @"BepInEx\plugins\a ""b"""]));
        Assert.Equal(["**/*.log", "**/*.tmp", "BepInEx/plugins/a \"b\""], _settings.View(text).Never.Select(entry => entry.Path));
        text = _settings.Change(text, new AddPaths(SyncList.Headless, ["BepInEx/config/map.cfg"]));
        Assert.Equal("BepInEx/config/map.cfg", Assert.Single(_settings.View(text).Headless).Path);
    }

    [Theory]
    [InlineData(SyncList.Send, "BepInEx")]
    [InlineData(SyncList.Send, "BepInEx/config")] // Would delete the players' own settings.
    [InlineData(SyncList.Send, "BepInEx/plugins/map")] // Already sent.
    [InlineData(SyncList.Send, "BepInEx/config/gone.cfg")]
    [InlineData(SyncList.Send, "SPT_Runtime/user/mods")]
    [InlineData(SyncList.Send, "SPT_Runtime/user/profiles")]
    [InlineData(SyncList.Send, "SPT_Runtime/user/mods/../profiles")]
    [InlineData(SyncList.Send, "/etc/passwd")]
    [InlineData(SyncList.Never, "")]
    [InlineData(SyncList.Never, "../x")]
    [InlineData(SyncList.Never, "C:/x")]
    [InlineData(SyncList.Never, "**/*.log")]
    [InlineData(SyncList.Never, "BepInEx/plugins")] // NarcoNet would not start.
    [InlineData(SyncList.Never, "BepInEx/plugins/**")]
    [InlineData(SyncList.Never, "**/*.dll")] // Fika is one of them.
    [InlineData(SyncList.Headless, "BepInEx/plugins/fika/")]
    public void Paths_that_would_do_harm_are_refused(SyncList list, string path) =>
        Assert.Throws<FileRefusedException>(() => _settings.Change(Small, new AddPaths(list, [path])));

    [Theory]
    [InlineData("syncPaths: [BepInEx/plugins]\n")]
    [InlineData("{syncPaths: [BepInEx/plugins]}\n")]
    [InlineData("syncPaths:\n  - &a BepInEx/plugins\n")]
    [InlineData("syncPaths:\n  - BepInEx/plugins\nexclusions:\n  - |\n    a/b\n")]
    [InlineData("syncPaths:\n  - BepInEx/plugins\nexclusions:\n  -\n    a/b\n")]
    [InlineData("- a\n")]
    [InlineData("")]
    [InlineData("a: [")]
    public void Unusual_layouts_are_refused(string text) =>
        Assert.Throws<FileRefusedException>(() => _settings.Change(text,
            new SetSending(Map, text.StartsWith("syncPaths: [") ? Sending.Choice : Sending.Never)));

    [Fact]
    public void Only_files_for_players_can_be_browsed()
    {
        Assert.Equal(["BepInEx", "SPT_Runtime/user/mods"], _settings.Browse("").Select(file => file.Path));
        Assert.Equal([new SyncFile("map", Map, true), new SyncFile("Loot.dll", Loot, false)], _settings.Browse("BepInEx/plugins"));
        Assert.Equal("SPT_Runtime/user/mods/some-mod/config.json", _settings.Browse("SPT_Runtime/user/mods/some-mod").Single().Path);
        foreach (var path in new[] { "SPT_Runtime", "SPT_Runtime/user", "SPT_Runtime/user/mods/..", "BepInEx/../data", "/", "BepInEx/none", Loot })
            Assert.Throws<FileRefusedException>(() => _settings.Browse(path));
    }

    [Fact]
    public void NarcoNet_is_found_by_its_file()
    {
        Assert.Null(_settings.Find());
        Write(Path.Combine(_paths.UserMods, "renamed", "NarcoNet.Server.dll"));
        Assert.Equal(new SyncInstall("renamed", null), _settings.Find());
        Write(Path.Combine(_paths.UserMods, "renamed", "config.json"));
        Write(Path.Combine(_paths.UserMods, "renamed", "config.yaml"));
        Assert.Equal(new SyncInstall("renamed", "config.yaml"), _settings.Find());
    }

    [Fact]
    public void Reads_the_product_version()
    {
        NarcoNetDll.Put(Path.Combine(_paths.UserMods, "NarcoNet-Server"));
        Write(Path.Combine(_paths.UserMods, "NarcoNet-Server", "config.yaml"));
        Assert.Equal(new SyncInstall("NarcoNet-Server", "config.yaml", new Version(2, 2, 0)), _settings.Find());
        NarcoNetDll.Put(Path.Combine(_paths.UserMods, "NarcoNet-Server"), "2.1.0"); // As after an update.
        Assert.Equal(new Version(2, 1, 0), _settings.Find()!.Version);
    }

    [Theory]
    [InlineData("2.1.9", "config.yaml", false)]
    [InlineData("2.2.0", "config.yaml", true)]
    [InlineData("3.0.0", "config.yaml", true)]
    [InlineData(null, "config.yaml", false)]
    [InlineData("2.2.0", "config.jsonc", false)]
    [InlineData("2.2.0", null, false)] // SPT has not run with it yet.
    public void Groups_need_2_2_0(string? version, string? file, bool possible) =>
        Assert.Equal(possible, new SyncInstall("x", file, version is null ? null : Version.Parse(version)).HasGroups);
}
