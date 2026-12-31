using System.IO.Compression;
using System.Text;
using System.Text.RegularExpressions;
using Manager.Core;
using Manager.Core.Archives;
using Manager.Core.ClientSettings;
using Manager.Core.Files;
using Manager.Core.Mods;
using Manager.Core.NarcoNet;
using Manager.Core.Packs;
using YamlDotNet.Serialization;
using FileRule = Manager.Core.NarcoNet.FileRule;

namespace Manager.Tests;

public sealed class NarcoNetSettingsFileTests : IDisposable
{
    private const string Id = "0123456789abcdef0123456789abcdef";
    private const string MapsPath = "BepInEx/config/com.mpstark.dynamicmaps.cfg", Other = "BepInEx/config/some.mod.cfg", Sain = "BepInEx/config/SAIN/own.json";
    private const string Markers = "2. Dynamic Markers", Boss = "Show Boss Markers", Icon = "Icon size";
    private const string MapsText = "[2. Dynamic Markers]\nShow Boss Markers = false\nIcon size = 1.2\n";
    private const string Config = "syncPaths:\n  - BepInEx/plugins\nprofiles:\n  admin:\n    fikaAdmins: true\n";

    private readonly string _temp = Directory.CreateTempSubdirectory("narconet-settings-").FullName;
    private readonly ManagerPaths _paths;
    private readonly ClientSettingsStore _store;
    private readonly NarcoNetSettingsFile _file;
    private readonly string _mod;

    public NarcoNetSettingsFileTests()
    {
        _paths = new ManagerPaths(Path.Combine(_temp, "spt"), Path.Combine(_temp, "data"));
        _store = new ClientSettingsStore(_paths);
        var sync = new SyncSettings(_paths, new ModStore(_paths));
        _file = new NarcoNetSettingsFile(_store, sync, new SyncConfigFile(sync, _paths), _paths);
        _mod = Path.Combine(_paths.UserMods, "NarcoNet-Server");
        NarcoNetDll.Put(_mod);
        File.WriteAllText(ConfigFile, Config);
    }

    public void Dispose() => Directory.Delete(_temp, true);

    private string ConfigFile => Path.Combine(_mod, "config.yaml");
    private string SettingsFile => Path.Combine(_mod, "settings.yaml");

    private static ClientFileState State(string path, string text, IReadOnlyList<SettingChoice>? choices = null, MenuChoice? menu = null,
        params (string Name, GroupPart Part)[] groups) =>
        new(path, text, "", false, false, choices ?? [], false, menu, Groups: groups.ToDictionary(g => g.Name, g => g.Part));

    private static string? Text(params ClientFileState[] files) => NarcoNetRules.Of(files, ["admin"], Id);

    private void Save(string path, string text, IReadOnlyList<SettingChoice>? choices = null, FileRule? file = null, MenuChoice? menu = null) =>
        _store.Save(path, _store.Put(path, text).Version, text, choices ?? [], false, menu, file);

    private void Lock() => Save(MapsPath, MapsText, [new(Markers, Boss, Choice.Must, 0)]);

    private void Send() => _file.ModsChanged([]);

    // ---- The text ----

    [Fact]
    public void Writes_the_example_above() => Assert.Equal("""
        # Made by SPT Server Manager on its page "Client mods". Change it there, not here.
        takesOver: "0123456789abcdef0123456789abcdef"
        everyone:
          "com.mpstark.dynamicmaps.cfg":
            "2. Dynamic Markers":
              "Show Boss Markers": { value: "false", rule: locked }
              "Icon size": { value: "1.2", rule: start, round: 7 }
          "some.mod.cfg": { f12: hidden }
        admin:
          "com.mpstark.dynamicmaps.cfg":
            "2. Dynamic Markers":
              "Show Boss Markers": { value: "true", rule: start, round: 9 }

        """.ReplaceLineEndings("\n"), Example());

    private static string? Example() => Text(
        State(MapsPath, MapsText, [new(Markers, Boss, Choice.Must, 1), new(Markers, Icon, Choice.Start, 7)],
            groups: ("admin", new([new(Markers, Boss, Choice.Start, "true", 9, null)]))),
        State(Other, "[A]\nB = 1\n", menu: MenuChoice.Hidden));

    [Theory]
    [InlineData("yes")]
    [InlineData("1.20")]
    [InlineData("null")]
    [InlineData("")]
    [InlineData("a \"b\" \\ c")]
    [InlineData("x: y # z")]
    [InlineData("ü 日本 😀")]
    [InlineData("a\tb\u2028c")]
    public void Keeps_every_name_and_value(string value)
    {
        var name = value.Trim().Length == 0 || value.AsSpan().ContainsAny("\"\\\t\u2028") ? "Plain" : value;
        var yaml = Text(State(MapsPath, $"[{name}]\n{name} = {value}\n", [new(name, name, Choice.Must, 1)]))!;

        var read = new DeserializerBuilder().Build().Deserialize<Dictionary<string, object>>(yaml);
        object At(object map, string key) => ((Dictionary<object, object>)map)[key];
        Assert.Equal(value, At(At(At(At(read["everyone"], "com.mpstark.dynamicmaps.cfg"), name), name), "value"));
    }

    [Fact]
    public void Own_is_only_said_to_a_group_when_everyone_has_another_rule()
    {
        GroupPart own = new([new(Markers, Boss, Choice.Own, null, 0, null)]);
        Assert.Contains("\"Show Boss Markers\": { rule: own }", Text(State(MapsPath, MapsText, [new(Markers, Boss, Choice.Must, 1)], groups: ("admin", own))));
        Assert.Null(Text(State(MapsPath, MapsText, [new(Markers, Boss, Choice.Own, 3)], groups: ("admin", own))));
    }

    [Fact]
    public void A_setting_that_is_gone_from_the_file_is_left_out() =>
        Assert.Null(Text(State(MapsPath, "[Other]\nA = 1\n", [new(Markers, Boss, Choice.Must, 1)],
            groups: ("admin", new([new(Markers, Boss, Choice.Must, "true", 1, null)])))));

    [Fact]
    public void A_file_can_have_a_choice_for_all_of_it_and_for_single_settings()
    {
        var text = Text(State(MapsPath, MapsText, [new(Markers, Boss, Choice.Own, 0, MenuChoice.Shown)], MenuChoice.Hidden));
        Assert.Contains("    f12: hidden\n    \"2. Dynamic Markers\":\n      \"Show Boss Markers\": { f12: shown }\n", text);
    }

    [Fact]
    public void Groups_that_NarcoNet_does_not_have_are_left_out()
    {
        var file = State(MapsPath, MapsText, groups: ("gone", new([new(Markers, Boss, Choice.Must, "true", 1, null)])));
        Assert.Null(Text(file));
    }

    [Fact]
    public void What_NarcoNet_refuses_is_left_out() =>
        Assert.Null(Text(State("BepInEx/config/com.madmanbeavis.narconet.client.cfg", "[A]\nB = 1\n", [new("A", "B", Choice.Must, 1)])));

    // ---- The file ----

    [Fact]
    public void Is_written_when_something_is_chosen_and_kept_when_nothing_is_any_more()
    {
        Send();
        Assert.False(File.Exists(SettingsFile));
        Assert.Equal(NarcoNetFileState.NotWritten, _file.State);

        Lock();
        Send();
        Assert.Contains("rule: locked", File.ReadAllText(SettingsFile));
        Assert.Contains(_store.Server, File.ReadAllText(SettingsFile));
        Assert.Equal(NarcoNetFileState.Ours, _file.State);

        Save(MapsPath, MapsText);
        Send();
        Assert.Equal(NarcoNetRules.Nothing(_store.Server), File.ReadAllText(SettingsFile));
        Assert.Equal(NarcoNetFileState.Ours, _file.State);
    }

    [Fact]
    public void A_cut_off_while_writing_is_not_a_change_by_hand()
    {
        Lock();
        Send();
        var before = File.ReadAllBytes(SettingsFile);
        Save(MapsPath, MapsText, [new(Markers, Icon, Choice.Must, 0)]);
        Send();
        File.WriteAllBytes(SettingsFile, before); // The hash was saved, and then the power went.

        Assert.Equal(NarcoNetFileState.Ours, _file.State);
        Send();
        Assert.Contains("Icon size", File.ReadAllText(SettingsFile));
    }

    [Fact]
    public void A_hand_written_file_is_left_alone()
    {
        File.WriteAllText(SettingsFile, "everyone:\n");
        Lock();
        Send();
        Assert.Equal((NarcoNetFileState.Blocked, "everyone:\n"), (_file.State, File.ReadAllText(SettingsFile)));
    }

    [Fact]
    public void A_file_that_was_changed_by_hand_is_left_alone()
    {
        Lock();
        Send();
        File.AppendAllText(SettingsFile, "# mine\n");
        var mine = File.ReadAllText(SettingsFile);
        Save(MapsPath, MapsText);
        Send();
        Assert.Equal((NarcoNetFileState.Blocked, mine), (_file.State, File.ReadAllText(SettingsFile)));
    }

    [Fact]
    public void Replacing_keeps_the_old_one()
    {
        Lock();
        foreach (var text in new[] { "one: {}\n", "two: {}\n" })
        {
            File.WriteAllText(SettingsFile, text);
            var kept = _file.ReplaceHandWritten();
            Assert.Equal(_paths.ClientSettings, Path.GetDirectoryName(kept));
            Assert.Equal(text, File.ReadAllText(kept!));
            Assert.Equal(NarcoNetFileState.Ours, _file.State);
            Assert.Contains("rule: locked", File.ReadAllText(SettingsFile));
        }
        Assert.Equal(2, Directory.GetFiles(_paths.ClientSettings, "settings.before*").Length);
        Assert.Null(_file.ReplaceHandWritten());
    }

    [Theory]
    [InlineData("2.1.0", true)]
    [InlineData("2.2.0", false)]
    public void Nothing_is_written_for_an_older_NarcoNet(string version, bool hasConfig)
    {
        NarcoNetDll.Put(_mod, version);
        if (!hasConfig) File.Delete(ConfigFile); // It has not run yet.
        Lock();
        Send();
        Assert.Equal(NarcoNetFileState.NotPossible, _file.State);
        Assert.False(File.Exists(SettingsFile));
    }

    [Fact]
    public void An_update_of_NarcoNet_keeps_the_file()
    {
        Directory.Delete(_mod, true);
        var files = new ModFiles(_paths, new ModArchive([new ZipArchiveReader()]), new ModStore(_paths));
        var installed = files.Install(new(9, "narconet", "NarcoNet", "2.2.0", 1, false, [], [], []), Zip("1"), []);
        File.WriteAllText(ConfigFile, Config);
        Lock();
        Send();
        var text = File.ReadAllText(SettingsFile);

        files.Install(installed with { Version = "2.2.1", VersionId = 2, ServerFiles = [], ClientFiles = [] }, Zip("2"), [installed]);
        Assert.Equal(text, File.ReadAllText(SettingsFile));
        Assert.Equal(NarcoNetFileState.Ours, _file.State);

        string Zip(string readme)
        {
            var path = Path.Combine(_temp, readme + ".zip");
            using var zip = ZipFile.Open(path, ZipArchiveMode.Create);
            using (var dll = zip.CreateEntry("SPT_Runtime/user/mods/NarcoNet-Server/NarcoNet.Server.dll").Open()) dll.Write(NarcoNetDll.Bytes());
            using (var text = zip.CreateEntry("SPT_Runtime/user/mods/NarcoNet-Server/readme.txt").Open()) text.Write(Encoding.UTF8.GetBytes(readme));
            return path;
        }
    }

    [LinuxFact]
    public void Nothing_is_written_through_a_link()
    {
        var secret = Path.Combine(_temp, "secret");
        File.WriteAllText(secret, "secret");
        File.CreateSymbolicLink(SettingsFile, secret);
        Lock();
        Send();
        Assert.Equal(NarcoNetFileState.Blocked, _file.State);
        Assert.Throws<FileRefusedException>(_file.ReplaceHandWritten);
        Assert.Equal("secret", File.ReadAllText(secret));
    }

    // ---- Whole files ----

    [Fact]
    public void Files_that_were_sent_are_put_into_config_yaml_first()
    {
        Save(Sain, "{}", file: FileRule.Always);
        Send();
        Assert.Equal(FileRule.Always, _file.Config.Says(Sain).Everyone.Rule);
        Assert.Equal(Config, File.ReadAllText(Path.Combine(_paths.ClientSettings, "config.before.yaml")));
        Assert.Equal(NarcoNetFileState.Ours, _file.State);
    }

    [Fact]
    public void If_config_yaml_refuses_a_file_nothing_is_switched_over()
    {
        var text = Config + "exclusions:\n  - \"**/*.json\"\n";
        File.WriteAllText(ConfigFile, text);
        Save(Sain, "{}", file: FileRule.Always);
        Assert.Contains("Never send", Assert.Throws<FileRefusedException>(Send).Message);
        Assert.Equal((false, text), (File.Exists(SettingsFile), File.ReadAllText(ConfigFile)));
    }

    [Fact]
    public void A_file_for_a_group_and_its_end()
    {
        Lock();
        Send();
        var saved = _store.SaveGroup(Sain, _store.Put(Sain, "{}").Version, "admin", new([], File: FileRule.Once));
        Send();
        var says = _file.Config.Says(Sain);
        Assert.True(says.OnlyForGroups);
        Assert.Equal((FileRule.Own, FileRule.Once), (says.Everyone.Rule, says.Groups["admin"].Rule));

        _store.Remove(Sain, saved.Version);
        Send();
        Assert.Equal(Config, File.ReadAllText(ConfigFile));
    }

    [Fact]
    public void A_file_chosen_while_an_older_NarcoNet_was_there_is_told_to_the_new_one()
    {
        Lock();
        Send();
        NarcoNetDll.Put(_mod, "2.1.0");
        Save(Sain, "{}", file: FileRule.Always);
        Send();
        Assert.Equal(Config, File.ReadAllText(ConfigFile));

        NarcoNetDll.Put(_mod);
        Send();
        Assert.Equal(FileRule.Always, _file.Config.Says(Sain).Everyone.Rule);
    }

    [Fact]
    public void A_refused_file_holds_nothing_else_back_and_is_tried_again()
    {
        Lock();
        Send();
        File.WriteAllText(ConfigFile, Config + "exclusions:\n  - \"**/*.json\"\n");
        Save(Sain, "{}", file: FileRule.Always);
        Save(Other, "[A]\nB = 1\n", menu: MenuChoice.Hidden);
        Assert.Throws<FileRefusedException>(Send);
        Assert.Contains("some.mod.cfg", File.ReadAllText(SettingsFile));

        File.WriteAllText(ConfigFile, Config);
        Send();
        Assert.Equal(FileRule.Always, _file.Config.Says(Sain).Everyone.Rule);
    }

    [Fact]
    public void Line_ends_and_the_mark_of_config_yaml_stay()
    {
        File.WriteAllText(ConfigFile, Config.Replace("\n", "\r\n"), new UTF8Encoding(true));
        Save(Sain, "{}", file: FileRule.Always);
        Send();
        Assert.Equal([0xEF, 0xBB, 0xBF], File.ReadAllBytes(ConfigFile)[..3]);
        Assert.DoesNotMatch(new Regex("(?<!\r)\n"), File.ReadAllText(ConfigFile));
    }
}
