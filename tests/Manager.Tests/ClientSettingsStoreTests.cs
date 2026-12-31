using System.Text;
using Manager.Core;
using Manager.Core.ClientSettings;
using Manager.Core.Files;
using Manager.Core.NarcoNet;

namespace Manager.Tests;

public sealed class ClientSettingsStoreTests : IDisposable
{
    private const string Maps = "BepInEx/config/maps.cfg";
    private const string Preset = "BepInEx/plugins/SAIN/hard.json";
    private const string Cfg = """
        [Keys]

        # Setting type: KeyboardShortcut
        # Default value: M
        Open = M + LeftShift

        [Map]

        # Setting type: Boolean
        # Default value: true
        Bosses = true

        # Setting type: Int32
        # Default value: 0
        # Acceptable value range: From 0 to 3
        Level = 1

        """;

    private readonly string _temp = Directory.CreateTempSubdirectory("client-settings-").FullName;
    private readonly ManagerPaths _paths;
    private readonly ClientSettingsStore _store;

    public ClientSettingsStoreTests()
    {
        _paths = new ManagerPaths(Path.Combine(_temp, "spt"), Path.Combine(_temp, "data"));
        _store = new ClientSettingsStore(_paths);
    }

    public void Dispose() => Directory.Delete(_temp, true);

    private static SettingChoice Of(string key, Choice choice, string section = "Map") => new(section, key, choice, 0);

    private ClientFileState Choose(params SettingChoice[] choices)
    {
        var file = _store.Read(Maps);
        return _store.Save(Maps, file.Version, file.Text, choices, send: false);
    }

    private Choice ChoiceOf(string key) => _store.Read(Maps).Choices.SingleOrDefault(c => c.Key == key)?.Choice ?? Choice.Own;

    [Fact]
    public void After_an_upload_nothing_is_chosen()
    {
        var cfg = _store.Put(Maps, Cfg);
        var json = _store.Put(Preset, "{}");

        Assert.Equal((false, false), (cfg.Whole, cfg.Send));
        Assert.Equal((true, false), (json.Whole, json.Send));
        Assert.All(cfg.Choices, c => Assert.Equal(Choice.Own, c.Choice));
        Assert.Equal([Maps, Preset], new ClientSettingsStore(_paths).All().Select(f => f.Path));
        var rules = SettingRules.Of(_store.All());
        Assert.Empty(rules.Settings);
        Assert.Empty(rules.Files);
    }

    [Fact]
    public void Uploading_again_keeps_the_choices()
    {
        _store.Put(Maps, Cfg);
        Choose(Of("Bosses", Choice.Must));

        // Windows does not look at the letter case of a name.
        var file = _store.Put("BepInEx/Config/MAPS.cfg", Cfg.Replace("Bosses = true", "Bosses = false"));

        Assert.Equal(Maps, Assert.Single(_store.All()).Path);
        Assert.Equal(Maps, file.Path);
        var rule = Assert.Single(SettingRules.Of(_store.All()).Settings);
        Assert.Equal(("maps.cfg", "Map", "Bosses", "false", true), (rule.File, rule.Section, rule.Key, rule.Value, rule.Always));
    }

    [Fact]
    public void A_choice_whose_setting_is_gone_stays_but_is_not_a_rule()
    {
        _store.Put(Maps, Cfg);
        Choose(Of("Bosses", Choice.Must), Of("Level", Choice.Start));

        _store.Put(Maps, Cfg.Replace("Bosses", "Boss markers"));
        Assert.Equal(Choice.Must, ChoiceOf("Bosses"));
        Assert.Equal(["Level"], SettingRules.Of(_store.All()).Settings.Select(s => s.Key));

        Choose(_store.Read(Maps).Choices.ToArray());
        Assert.Equal(Choice.Must, ChoiceOf("Bosses"));
    }

    [Fact]
    public void Rules_hold_only_chosen_settings()
    {
        _store.Put(Maps, Cfg.Replace("M + LeftShift", "my secret"));
        Choose(Of("Bosses", Choice.Must), Of("Open", Choice.Own, "Keys"));

        var rules = SettingRules.Of(_store.All());
        Assert.Equal("Bosses", Assert.Single(rules.Settings).Key);
        Assert.DoesNotContain("my secret", rules.Write());
    }

    [Fact]
    public void A_starting_value_is_given_again_in_a_new_round()
    {
        _store.Put(Maps, Cfg);
        var file = Choose(Of("Level", Choice.Start));
        Assert.Equal((false, 1), Rule());

        file = _store.Again(Maps, file.Version, "Map", "Level");
        Assert.Equal((false, 2), Rule());

        // The page cannot turn it back, and it survives other choices in between.
        Choose(Of("Level", Choice.Own));
        Choose(new SettingChoice("Map", "Level", Choice.Start, 1));
        Assert.Equal((false, 2), Rule());
        Assert.Throws<FileRefusedException>(() => _store.Again(Maps, _store.Read(Maps).Version, "Map", "Bosses"));

        (bool, int) Rule() => SettingRules.Of(_store.All()).Settings.Select(s => (s.Always, s.Round)).Single();
    }

    private int Round() => SettingRules.Of(_store.All()).Settings.Single().Round;

    [Fact]
    public void Giving_it_again_after_an_undo_reaches_those_who_had_it()
    {
        _store.Put(Maps, Cfg);
        var again = _store.Again(Maps, Choose(Of("Level", Choice.Start)).Version, "Map", "Level");
        var given = Round();

        _store.Again(Maps, _store.Undo(Maps, again.Version).Version, "Map", "Level");
        Assert.True(Round() > given);
    }

    [Fact]
    public void A_starting_value_after_removing_the_file_reaches_those_who_had_one()
    {
        _store.Put(Maps, Cfg);
        var file = _store.Again(Maps, Choose(Of("Level", Choice.Start)).Version, "Map", "Level");
        var given = Round();

        _store.Remove(Maps, file.Version);
        _store.Put(Maps, Cfg);
        Choose(Of("Level", Choice.Start));
        Assert.True(Round() > given);
    }

    [Fact]
    public void Another_choice_in_between_does_not_give_it_again()
    {
        _store.Put(Maps, Cfg);
        Choose(Of("Level", Choice.Start));
        var given = Round();
        Choose(Of("Bosses", Choice.Own));
        Choose(Of("Level", Choice.Start));
        Assert.Equal(given, Round());
    }

    [Theory]
    [InlineData("[Map]\nBob's = 1\n", "Map", "Bob's")]
    [InlineData("[Map]\nSize [m] = 1\n", "Map", "Size [m]")]
    [InlineData("[it's]\nLevel = 1\n", "it's", "Level")]
    public void A_name_that_BepInEx_refuses_cannot_be_sent(string text, string section, string key)
    {
        var file = _store.Put(Maps, text);
        var error = Assert.Throws<FileRefusedException>(() => _store.Save(Maps, file.Version, text, [Of(key, Choice.Must, section)], false));
        Assert.Contains(key, error.Message);
        Assert.Empty(SettingRules.Of(_store.All()).Settings);
    }

    [Fact]
    public void A_whole_config_file_becomes_a_file_rule()
    {
        var file = _store.Put("BepInEx/config/SAIN/hard.json", "{}");
        _store.Save(file.Path, file.Version, "{ }", [], send: true);

        var rule = Assert.Single(SettingRules.Of(_store.All()).Files);
        Assert.Equal(("files/SAIN/hard.json", "SAIN/hard.json"), (rule.From, rule.To));
    }

    [Fact]
    public void A_whole_plugin_file_is_not_in_the_rules()
    {
        var file = _store.Put(Preset, "{}");
        Assert.True(_store.Save(Preset, file.Version, "{}", [], send: true).Send);
        Assert.Empty(SettingRules.Of(_store.All()).Files);
    }

    [Fact]
    public void Refuses_values_that_do_not_fit()
    {
        var file = _store.Put(Maps, Cfg);
        var error = Assert.Throws<FileRefusedException>(() => _store.Save(Maps, file.Version, Cfg.Replace("Level = 1", "Level = 4"), [], false));
        Assert.Contains("Map", error.Message);
        Assert.Contains("Level", error.Message);
        Assert.Equal(file, _store.Read(Maps) with { Choices = file.Choices });
    }

    [Fact]
    public void Refuses_broken_json()
    {
        var file = _store.Put(Preset, "{}");
        Assert.Throws<FileRefusedException>(() => _store.Save(Preset, file.Version, "{", [], true));
        Assert.Equal("{}", _store.Read(Preset).Text);

        // Some mods have their own kind of JSON.
        file = _store.Put(Preset, "{ own }");
        Assert.Equal("{ own 2 }", _store.Save(Preset, file.Version, "{ own 2 }", [], true).Text);
    }

    [Fact]
    public void Refuses_an_old_version()
    {
        var first = _store.Put(Maps, Cfg);
        var second = Choose(Of("Bosses", Choice.Must));

        Assert.NotEqual(first.Version, second.Version);
        Assert.Throws<FileChangedException>(() => _store.Save(Maps, first.Version, Cfg, [], false));
        Assert.Throws<FileChangedException>(() => _store.Undo(Maps, first.Version));
        Assert.Throws<FileChangedException>(() => _store.Remove(Maps, first.Version));
        Assert.Throws<FileChangedException>(() => _store.Again(Maps, first.Version, "Map", "Bosses"));
        Assert.Equal(Choice.Must, ChoiceOf("Bosses"));
    }

    [Theory]
    [InlineData("BepInEx/config/BepInEx.cfg")]
    [InlineData("bepinex/config/bepinex.cfg")]
    [InlineData("BepInEx/config/com.madmanbeavis.narconet.cfg")]
    [InlineData("BepInEx/config/com.madmanbeavis.sptservermanager.cfg")]
    [InlineData("BepInEx/config/ServerSettings.received.json")]
    [InlineData("BepInEx/plugins/ServerSettings/rules.json")]
    [InlineData("BepInEx/patchers/serversettings/a.json")]
    [InlineData("BepInEx/plugins/ServerSettings./rules.json")]
    [InlineData("BepInEx/core/a.json")]
    [InlineData("BepInEx/a.json")]
    [InlineData("BepInEx/config")]
    [InlineData("BepInEx/plugins/x.dll")]
    [InlineData("BepInEx/plugins/x.deps.json")]
    [InlineData("BepInEx/../x.cfg")]
    [InlineData("BepInEx/config/../../x.cfg")]
    [InlineData("BepInEx/config/a?.cfg")]
    [InlineData("user/mods/x.json")]
    [InlineData("x.cfg")]
    [InlineData("")]
    public void Refuses_files_that_are_not_for_players(string path)
    {
        Assert.Throws<FileRefusedException>(() => _store.Put(path, "{}"));
        Assert.Empty(_store.All());
    }

    [Fact]
    public void Warns_about_the_file_of_fika()
    {
        Assert.NotNull(UploadRules.Warning("BepInEx/config/com.fika.core.cfg"));
        Assert.Null(UploadRules.Warning(Maps));
    }

    [Fact]
    public void Refuses_files_that_are_too_large() =>
        Assert.Throws<FileRefusedException>(() => _store.Put(Preset, new string('ü', FileEditor.MaxBytes / 2 + 1)));

    [Fact]
    public void Undo_brings_back_text_and_choices_and_can_be_undone()
    {
        Assert.False(_store.Put(Maps, Cfg).CanUndo);
        var file = _store.Read(Maps);
        var text = Cfg.Replace("Level = 1", "Level = 2");
        var saved = _store.Save(Maps, file.Version, text, [Of("Level", Choice.Must)], false);
        Assert.True(saved.CanUndo);

        var undone = _store.Undo(Maps, saved.Version);
        Assert.Equal((Cfg, Choice.Own, file.Version), (undone.Text, ChoiceOf("Level"), undone.Version));

        Assert.Equal(text, _store.Undo(Maps, undone.Version).Text);
        Assert.Equal(Choice.Must, ChoiceOf("Level"));
    }

    [Fact]
    public void Keeps_the_line_ends_of_the_file()
    {
        var windows = Cfg.ReplaceLineEndings("\r\n");
        var file = _store.Put(Maps, windows);
        Assert.Equal(windows, _store.Save(Maps, file.Version, Cfg.ReplaceLineEndings("\n"), [], false).Text);
    }

    [Fact]
    public void Removed_files_are_gone_and_forgotten()
    {
        _store.Put(Maps, Cfg);
        _store.Remove(Maps, Choose(Of("Bosses", Choice.Must)).Version);

        Assert.Empty(_store.All());
        Assert.Throws<FileRefusedException>(() => _store.Read(Maps));
        Assert.False(_store.Put(Maps, Cfg).CanUndo);
        Assert.Equal(Choice.Own, ChoiceOf("Bosses"));
    }

    [Fact]
    public void Files_through_a_link_are_not_read()
    {
        _store.Put(Maps, Cfg);
        var file = Directory.GetFiles(_paths.ClientSettings, "maps.cfg", SearchOption.AllDirectories).Single();
        var secret = Path.Combine(_temp, "secret.cfg");
        File.WriteAllText(secret, "[Secret]\na = 1\n");
        File.Delete(file);
        try
        {
            File.CreateSymbolicLink(file, secret);
        }
        catch (IOException) when (OperatingSystem.IsWindows())
        {
            return; // Windows only allows it with developer mode.
        }
        Assert.ThrowsAny<Exception>(() => _store.Read(Maps));
    }

    [Theory]
    [InlineData("{ damaged")]
    [InlineData("null")]
    [InlineData("{\"BepInEx/config/maps.cfg\":null}")]
    [InlineData("{\"../../x.cfg\":{\"Send\":true,\"Choices\":[]}}")]
    public void Damaged_choices_are_an_error_and_not_nothing(string content)
    {
        _store.Put(Maps, Cfg);
        File.WriteAllText(Path.Combine(_paths.ClientSettings, "choices.json"), content);
        Assert.Throws<InvalidDataException>(() => _store.All());
    }

    // ---- Groups, F12 and whole files ----

    private static GroupSetting For(string key, Choice? choice, string? value = null, MenuChoice? menu = null, string section = "Map") =>
        new(section, key, choice, value, 0, menu);

    private ClientFileState ForGroup(string group, params GroupSetting[] settings) =>
        _store.SaveGroup(Maps, _store.Read(Maps).Version, group, new GroupPart(settings));

    [Fact]
    public void Reads_the_choices_of_1_6_0()
    {
        _store.Put(Maps, Cfg);
        _store.Put(Preset, "{}");
        File.WriteAllText(Path.Combine(_paths.ClientSettings, "rounds.json"), """{"Server":"0123456789abcdef0123456789abcdef","Last":4}""");
        File.WriteAllText(Path.Combine(_paths.ClientSettings, "choices.json"), """
            {
              "BepInEx/config/maps.cfg": {
                "Send": false,
                "Choices": [
                  { "Section": "Map", "Key": "Bosses", "Choice": "Must", "Round": 1 },
                  { "Section": "Map", "Key": "Level", "Choice": "Start", "Round": 4 }
                ]
              },
              "BepInEx/plugins/SAIN/hard.json": {
                "Send": true,
                "Choices": []
              }
            }
            """);
        var file = _store.Read(Maps);
        Assert.Equal([new("Map", "Bosses", Choice.Must, 1), new("Map", "Level", Choice.Start, 4)], file.Choices);
        Assert.Null(file.Groups);
        Assert.Equal((true, FileRule.Always), (_store.Read(Preset).Send, _store.Read(Preset).File));

        // Its way of telling versions apart still holds, or nothing from before could be undone.
        Assert.Equal(Hash("""
            {
              "Send": false,
              "Choices": [
                {
                  "Section": "Map",
                  "Key": "Bosses",
                  "Choice": "Must",
                  "Round": 1
                },
                {
                  "Section": "Map",
                  "Key": "Level",
                  "Choice": "Start",
                  "Round": 4
                }
              ]
            }
            """.ReplaceLineEndings(Environment.NewLine) + Cfg), file.Version);
        Assert.Equal([1, 4], Choose(Of("Bosses", Choice.Must), Of("Level", Choice.Start)).Choices.Select(c => c.Round));

        static string Hash(string text) => Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes(text)));
    }

    [Fact]
    public void A_group_holds_only_what_is_different()
    {
        _store.Put(Maps, Cfg);
        Choose(Of("Bosses", Choice.Must));
        var file = ForGroup("admin", For("Bosses", Choice.Own), For("Level", null, menu: MenuChoice.Hidden), For("Open", null, section: "Keys"));
        Assert.Equal([For("Bosses", Choice.Own), For("Level", null, menu: MenuChoice.Hidden)], file.For("ADMIN")!.Settings);
        Assert.Null(file.For("vip"));
        Assert.Equal(Choice.Must, ChoiceOf("Bosses"));
        Assert.Equal(Cfg, file.Text);
    }

    [Fact]
    public void A_group_has_its_own_value()
    {
        _store.Put(Maps, Cfg);
        Choose(Of("Level", Choice.Start));
        var part = ForGroup("admin", For("Level", Choice.Start, " 3 "), For("Bosses", Choice.Must, "false")).For("admin")!;
        Assert.Equal([("3", 2), ("false", 2)], part.Settings.Select(s => (s.Value!, s.Round)));
        Assert.Equal("1", Assert.Single(SettingRules.Of(_store.All()).Settings).Value);
    }

    [Theory]
    [InlineData("Level", "4")]
    [InlineData("Level", null)]
    [InlineData("Bosses", "maybe")]
    [InlineData("Bosses", "true\nx = 1")]
    [InlineData("Gone", "1")]
    public void A_value_that_does_not_fit_is_refused_for_a_group(string key, string? value)
    {
        var file = _store.Put(Maps, Cfg);
        Assert.Contains(key, Assert.Throws<FileRefusedException>(() => ForGroup("admin", For(key, Choice.Must, value))).Message);
        Assert.Equal(file.Version, _store.Read(Maps).Version);
    }

    [Fact]
    public void Again_for_a_group_leaves_the_others()
    {
        _store.Put(Maps, Cfg);
        Choose(Of("Level", Choice.Start));
        ForGroup("vip", For("Level", Choice.Start, "2"));
        var file = ForGroup("admin", For("Level", Choice.Start, "3"));
        file = _store.Again(Maps, file.Version, "Map", "Level", "admin");
        Assert.Equal([1, 2, 4], [file.Choices.Single().Round, file.For("vip")!.Settings[0].Round, file.For("admin")!.Settings[0].Round]);
        file = _store.Again(Maps, file.Version, "Map", "Level");
        Assert.Equal([5, 2, 4], [file.Choices.Single().Round, file.For("vip")!.Settings[0].Round, file.For("admin")!.Settings[0].Round]);
        Assert.Throws<FileRefusedException>(() => _store.Again(Maps, file.Version, "Map", "Bosses", "admin"));
        Assert.Throws<FileRefusedException>(() => _store.Again(Maps, file.Version, "Map", "Level", "none"));
    }

    [Fact]
    public void A_group_that_goes_back_and_forth_does_not_get_a_value_again()
    {
        _store.Put(Maps, Cfg);
        var round = ForGroup("admin", For("Level", Choice.Start, "3")).For("admin")!.Settings[0].Round;
        ForGroup("admin");
        Assert.Equal(round, ForGroup("admin", For("Level", Choice.Start, "3")).For("admin")!.Settings[0].Round);
    }

    [Fact]
    public void Undo_brings_a_groups_choices_back()
    {
        _store.Put(Maps, Cfg);
        var first = ForGroup("admin", For("Level", Choice.Must, "3"));
        var second = ForGroup("admin", For("Level", Choice.Must, "2"));
        var undone = _store.Undo(Maps, second.Version);
        Assert.Equal(("3", first.Version), (undone.For("admin")!.Settings[0].Value, undone.Version));
        Assert.Equal("2", _store.Undo(Maps, undone.Version).For("admin")!.Settings[0].Value);
    }

    [Fact]
    public void Saving_everyone_keeps_the_groups()
    {
        _store.Put(Maps, Cfg);
        ForGroup("admin", For("Level", Choice.Must, "3"));
        Assert.NotNull(Choose(Of("Bosses", Choice.Must)).For("admin"));
        Assert.NotNull(_store.Put(Maps, Cfg + "# new\n").For("admin"));
        Assert.Equal("3", new ClientSettingsStore(_paths).Read(Maps).For("Admin")!.Settings[0].Value);
    }

    [Fact]
    public void A_second_tab_is_noticed()
    {
        var file = _store.Put(Maps, Cfg);
        ForGroup("admin", For("Level", Choice.Must, "3"));
        Assert.Throws<FileChangedException>(() => _store.Save(Maps, file.Version, Cfg, [Of("Bosses", Choice.Must)], false));
        Assert.Throws<FileChangedException>(() => _store.SaveGroup(Maps, file.Version, "vip", new GroupPart([])));
        Assert.Throws<FileChangedException>(() => _store.FileAgain(Maps, file.Version));
    }

    [Fact]
    public void A_group_setting_with_nothing_different_is_dropped()
    {
        var file = _store.Put(Maps, Cfg);
        Assert.Equal(file.Version, ForGroup("admin", For("Level", null)).Version);
        ForGroup("admin", For("Level", null, menu: MenuChoice.Greyed));
        file = ForGroup("admin", For("Level", null));
        Assert.Null(file.Groups);
        Assert.DoesNotContain("admin", File.ReadAllText(Path.Combine(_paths.ClientSettings, "choices.json")));
    }

    [Fact]
    public void A_choice_of_a_group_whose_setting_is_gone_stays_until_it_is_forgotten()
    {
        _store.Put(Maps, Cfg);
        var level = ForGroup("admin", For("Level", Choice.Must, "3")).For("admin")!.Settings[0];
        _store.Put(Maps, Cfg.Replace("Level", "Height"));
        Assert.Equal([level, For("Bosses", Choice.Own)], ForGroup("admin", level, For("Bosses", Choice.Own)).For("admin")!.Settings);
        Assert.Null(ForGroup("admin").Groups);
    }

    [Fact]
    public void What_F12_shows_is_kept_and_needs_no_value()
    {
        var file = _store.Put(Maps, Cfg);
        file = _store.Save(Maps, file.Version, Cfg, [Of("Level", Choice.Own) with { Menu = MenuChoice.Hidden }], false, MenuChoice.Greyed);
        Assert.Equal((MenuChoice.Greyed, MenuChoice.Hidden, 0), (file.Menu, file.Choices.Single().Menu, file.Choices.Single().Round));
        Assert.Empty(SettingRules.Of(_store.All()).Settings);

        file = Choose(Of("Level", Choice.Start)); // Now it needs a round.
        Assert.Equal((null, null, 1), (file.Menu, file.Choices.Single().Menu, file.Choices.Single().Round));
    }

    [Fact]
    public void A_whole_file_can_be_given_once_and_again()
    {
        var file = _store.Put(Preset, "{}");
        file = _store.Save(Preset, file.Version, "{}", [], true, file: FileRule.Once);
        Assert.Equal((true, FileRule.Once, 1), (file.Send, file.File, file.FileRound));
        file = _store.FileAgain(Preset, file.Version);
        Assert.Equal(2, file.FileRound); // Who has the file counts as having had the first round.

        file = _store.Save(Preset, file.Version, "{ }", [], send: true); // From a page that does not know about it.
        Assert.Equal((FileRule.Once, 2), (file.File, file.FileRound));
        file = _store.Save(Preset, file.Version, "{ }", [], true, file: FileRule.Always);
        Assert.Throws<FileRefusedException>(() => _store.FileAgain(Preset, file.Version));
        file = _store.Save(Preset, file.Version, "{ }", [], true, file: FileRule.Once);
        Assert.Equal(2, file.FileRound);
    }

    [Fact]
    public void A_whole_file_can_be_different_for_a_group()
    {
        var file = _store.Put(Preset, "{}");
        file = _store.SaveGroup(Preset, file.Version, "admin", new GroupPart([], File: FileRule.Once));
        file = _store.FileAgain(Preset, file.Version, "admin");
        Assert.Equal((FileRule.Own, FileRule.Once, 2), (file.File, file.For("admin")!.File!.Value, file.For("admin")!.FileRound));
        Assert.Throws<FileRefusedException>(() => _store.FileAgain(Preset, file.Version));
        Assert.Null(_store.SaveGroup(Preset, file.Version, "admin", new GroupPart([])).Groups);

        // Files with settings to choose from are never sent whole.
        file = _store.Put(Maps, Cfg);
        Assert.Null(_store.SaveGroup(Maps, file.Version, "admin", new GroupPart([], File: FileRule.Always)).Groups);
    }
}
