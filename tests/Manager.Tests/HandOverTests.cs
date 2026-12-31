using System.IO.Compression;
using System.Text.RegularExpressions;
using Manager.Core;
using Manager.Core.ClientSettings;
using Manager.Core.Mods;
using Manager.Core.NarcoNet;
using Manager.Core.Packs;
using ServerSettings.Shared;
using FileRule = Manager.Core.NarcoNet.FileRule;

namespace Manager.Tests;

/// <summary>What players get, and how, once NarcoNet looks after single settings and groups.</summary>
public sealed class HandOverTests : IDisposable
{
    private const string Maps = "BepInEx/config/maps.cfg", Own = "BepInEx/config/SAIN/own.json", Preset = "BepInEx/plugins/SAIN/hard.json";
    private const string SainDll = "BepInEx/plugins/SAIN/sain.dll", Tool = "BepInEx/plugins/Tool/tool.dll", ToolToo = "BepInEx/patchers/tool.dll";
    private const string RulesFile = "BepInEx/plugins/ServerSettings/rules.json";
    private const string MapsText = "[Map]\nBosses = false\nLevel = 1\n";
    private const string Plain = "syncPaths:\n  - BepInEx/plugins\n  - BepInEx/patchers\nprofiles:\n  admin:\n    fikaAdmins: true\n";
    private const string WithTool = Plain + "    only:\n      - BepInEx/plugins/Tool\n";

    private readonly string _temp = Directory.CreateTempSubdirectory("hand-over-").FullName;
    private readonly ManagerPaths _paths;
    private readonly ClientSettingsStore _store;
    private readonly PlayerPack _pack;
    private readonly ModsChangedGroup _changed;
    private readonly NarcoNetSettingsFile _narcoNet;
    private readonly string _mod;

    public HandOverTests()
    {
        _paths = new ManagerPaths(Path.Combine(_temp, "spt"), Path.Combine(_temp, "data")) { ServedClient = Path.Combine(_temp, "BepInEx") };
        var program = Path.Combine(_temp, "program");
        foreach (var file in new[] { "BepInEx/plugins/ServerSettings/ServerSettings.dll", "BepInEx/patchers/ServerSettings/ServerSettings.Patcher.dll" })
            Write(Path.Combine(program, file), "our program");
        _store = new ClientSettingsStore(_paths);
        var sync = new SyncSettings(_paths, new ModStore(_paths));
        var config = new SyncConfigFile(sync, _paths);
        _narcoNet = new NarcoNetSettingsFile(_store, sync, config, _paths);
        var extras = new ServerSettingsFiles(_store, _paths, program, _narcoNet);
        _pack = new PlayerPack(_paths, extras, config);
        _changed = new ModsChangedGroup(_narcoNet, new PackRebuilder(_pack), new ServedClientFiles(_paths, extras));
        _mod = Path.Combine(_paths.UserMods, "NarcoNet-Server");
        Install("2.2.0");
        File.WriteAllText(ConfigFile, Plain);
    }

    public void Dispose() => Directory.Delete(_temp, true);

    private string ConfigFile => Path.Combine(_mod, "config.yaml");
    private string SettingsFile => Path.Combine(_mod, "settings.yaml");

    private void Install(string version) => NarcoNetDll.Put(_mod, version);

    private static void Write(string file, string text)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        File.WriteAllText(file, text);
    }

    private InstalledMod Mod(int id, string name, params string[] files)
    {
        foreach (var file in files) Write(Path.Combine(_paths.ClientFiles(id), file), name);
        return new InstalledMod(id, name, name, "1", 1, false, [], [], files.Select(f => new InstalledFile(f, "hash")).ToList());
    }

    private void Save(string path, string text, FileRule? file = null, params SettingChoice[] choices) =>
        _store.Save(path, _store.Put(path, text).Version, text, choices, false, null, file);

    private void Lock() => Save(Maps, MapsText, null, new SettingChoice("Map", "Bosses", Choice.Must, 0), new SettingChoice("Map", "Level", Choice.Start, 0));

    private Dictionary<string, string> Zip()
    {
        if (!File.Exists(_pack.File)) return [];
        using var zip = ZipFile.OpenRead(_pack.File);
        return zip.Entries.ToDictionary(e => e.FullName, e =>
        {
            using var reader = new StreamReader(e.Open());
            return reader.ReadToEnd();
        });
    }

    private string[] Packed() => [.. Zip().Keys.Where(f => f.StartsWith("BepInEx/")).Order(StringComparer.Ordinal)];

    private string[] Served() => !Directory.Exists(_paths.ServedClient) ? [] :
        [.. Directory.GetFiles(_paths.ServedClient, "*", SearchOption.AllDirectories)
            .Select(f => "BepInEx/" + Path.GetRelativePath(_paths.ServedClient, f).Replace('\\', '/')).Order(StringComparer.Ordinal)];

    // ---- From Server Settings to NarcoNet ----

    private static readonly string[] AsIn160 =
    [
        "BepInEx/patchers/ServerSettings/ServerSettings.Patcher.dll", "BepInEx/plugins/ServerSettings/ServerSettings.dll",
        "BepInEx/plugins/ServerSettings/files/SAIN/own.json", RulesFile,
    ];

    [Fact]
    public void An_older_NarcoNet_gets_Server_Settings_as_before()
    {
        Install("2.1.0");
        Lock();
        Save(Own, "{}", FileRule.Always);
        _changed.ModsChanged([]);
        Assert.Equal(AsIn160, Served());
        Assert.Equal(AsIn160, Packed());
        Assert.Equal((false, Plain), (File.Exists(SettingsFile), File.ReadAllText(ConfigFile)));
    }

    [Fact]
    public void The_new_one_gets_none_of_it()
    {
        Lock();
        Save(Own, "{}", FileRule.Always);
        _changed.ModsChanged([]);
        Assert.Equal([Own], Served());
        Assert.Equal([Own], Packed());
    }

    [Fact]
    public void The_rounds_are_the_same_before_and_after()
    {
        Install("2.1.0");
        Lock();
        _store.Again(Maps, _store.Read(Maps).Version, "Map", "Level");
        _changed.ModsChanged([]);
        var before = Rules.Read(Zip()[RulesFile])!;

        Install("2.2.0");
        _changed.ModsChanged([]);
        var after = File.ReadAllText(SettingsFile);
        Assert.Contains($"takesOver: \"{before.Server}\"", after);
        Assert.Contains($"\"Level\": {{ value: \"1\", rule: start, round: {before.Settings.Single(s => s.Key == "Level").Round} }}", after);
        Assert.Contains(RulesFile, Zip()["REMOVE-THESE-FILES.txt"]);
    }

    [Fact]
    public void Going_back_to_an_older_NarcoNet_sends_Server_Settings_again()
    {
        Lock();
        _changed.ModsChanged([]);
        Assert.Empty(Served());
        Install("2.1.0");
        _changed.ModsChanged([]);
        Assert.Contains(RulesFile, Served());
    }

    [Fact]
    public void A_blocked_file_keeps_the_old_way()
    {
        File.WriteAllText(SettingsFile, "# mine\n");
        Lock();
        _changed.ModsChanged([]);
        Assert.Contains(RulesFile, Served());
    }

    [Fact]
    public void So_does_one_that_could_not_be_written()
    {
        // The refusal comes before settings.yaml.
        File.WriteAllText(ConfigFile, Plain + "exclusions:\n  - \"**/*.json\"\n");
        Lock();
        Save(Own, "{}", FileRule.Always);
        Assert.Contains("Never send", Assert.Throws<IOException>(() => _changed.ModsChanged([])).Message);
        Assert.False(File.Exists(SettingsFile));
        Assert.Equal(AsIn160, Served());
    }

    [Fact]
    public void A_file_that_was_sent_keeps_being_sent()
    {
        Install("2.1.0");
        Save(Own, "{}", FileRule.Always);
        Save(Preset, "ours", FileRule.Always);
        _changed.ModsChanged([]);
        Install("2.2.0");
        _changed.ModsChanged([]);
        Assert.Equal([Own, Preset], Served());
        Assert.True(SyncSettings.IsSent(File.ReadAllText(ConfigFile), Own));
        Assert.True(SyncSettings.IsSent(File.ReadAllText(ConfigFile), Preset));
    }

    [Fact]
    public void A_config_file_that_is_the_players_own_again_is_not_sent_but_still_there()
    {
        Save(Own, "{}", FileRule.Always);
        _changed.ModsChanged([]);
        Save(Own, "{}", FileRule.Own);
        _changed.ModsChanged([]);
        Assert.Equal([Own], Served()); // Or NarcoNet would delete it at the players.
        Assert.Empty(Packed());
        Assert.False(SyncSettings.IsSent(File.ReadAllText(ConfigFile), Own));
    }

    [Fact]
    public void A_file_for_the_first_time_is_only_in_the_pack_in_place_of_the_mods_own()
    {
        Save(Own, "{}", FileRule.Once);
        Save(Preset, "ours", FileRule.Once);
        _changed.ModsChanged([Mod(1, "SAIN", SainDll, Preset)]);
        Assert.Equal([Own, Preset, SainDll], Served());
        Assert.Equal([Preset, SainDll], Packed());
        Assert.Equal("ours", Zip()[Preset]);
    }

    // ---- Groups and the pack ----

    [Fact]
    public void A_groups_mod_is_not_in_the_pack()
    {
        File.WriteAllText(ConfigFile, WithTool);
        _changed.ModsChanged([Mod(1, "SAIN", SainDll), Mod(2, "Tool", Tool)]);
        Assert.Equal([SainDll], Packed());
        Assert.DoesNotContain("Tool", Zip()["MODS.txt"]);
        Assert.DoesNotContain("REMOVE-THESE-FILES.txt", Zip().Keys);
    }

    [Fact]
    public void NarcoNet_still_gets_it()
    {
        File.WriteAllText(ConfigFile, WithTool);
        _changed.ModsChanged([Mod(2, "Tool", Tool)]);
        Assert.Equal([Tool], Served());
    }

    [Fact]
    public void A_mod_that_is_partly_for_a_group_is_in_it_with_the_rest()
    {
        File.WriteAllText(ConfigFile, WithTool);
        _changed.ModsChanged([Mod(2, "Tool", Tool, ToolToo)]);
        Assert.Equal([ToolToo], Packed());
        Assert.Contains("Tool 1", Zip()["MODS.txt"]);
    }

    [Fact]
    public void A_broken_config_keeps_the_last_pack()
    {
        File.WriteAllText(ConfigFile, WithTool);
        InstalledMod[] mods = [Mod(1, "SAIN", SainDll), Mod(2, "Tool", Tool)];
        _changed.ModsChanged(mods);
        File.WriteAllText(ConfigFile, "profiles: [");
        Assert.Contains("one group only", Assert.Throws<IOException>(() => _changed.ModsChanged(mods)).Message);
        Assert.Equal([SainDll], Packed());
    }

    [Fact]
    public void Without_a_NarcoNet_that_knows_groups_nothing_is_left_out()
    {
        Install("2.1.0");
        File.WriteAllText(ConfigFile, WithTool);
        _changed.ModsChanged([Mod(2, "Tool", Tool)]);
        Assert.Equal([Tool], Packed());
    }

    [Theory]
    [InlineData(FileRule.Once)]
    [InlineData(FileRule.Always)]
    public void A_group_file_that_was_uploaded_is_left_out_too(FileRule rule)
    {
        _store.SaveGroup(Own, _store.Put(Own, "secret").Version, "admin", new([], File: rule));
        _changed.ModsChanged([Mod(1, "SAIN", SainDll)]);
        Assert.Equal([Own, SainDll], Served());
        Assert.Equal([SainDll], Packed());
        Assert.DoesNotContain("Server Settings", Zip()["MODS.txt"]);
        Assert.Matches(new Regex(@"only:\s+- ""BepInEx/config/SAIN/own.json"""), File.ReadAllText(ConfigFile));
    }

    [Fact]
    public void A_groups_value_is_nowhere_in_the_pack()
    {
        _store.SaveGroup(Maps, _store.Put(Maps, MapsText).Version, "admin", new([new("Map", "Level", Choice.Must, "secret", 0, null)]));
        _changed.ModsChanged([Mod(1, "SAIN", SainDll)]);
        Assert.Contains("secret", File.ReadAllText(SettingsFile));
        Assert.All(Zip(), file => Assert.DoesNotContain("secret", file.Key + file.Value));
    }
}
