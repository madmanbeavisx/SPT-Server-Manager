using System.Text;
using ServerSettings.Shared;

namespace Manager.Tests;

/// <summary>What happens in a player's game before the mods load.</summary>
public sealed class RuleApplierTests : IDisposable
{
    private const string Cfg = "## Made by Maps\r\n\r\n[Keys]\r\n\r\n# Setting type: KeyboardShortcut\r\nOpen = M + LeftShift\r\n\r\n[Map]\r\nBosses = true\r\nZoom = 1.5\r\n";

    private readonly string _temp = Directory.CreateTempSubdirectory("rules-").FullName;
    private readonly List<string> _log = [];

    private string Config => Path.Combine(_temp, "config");
    private string Data => Path.Combine(_temp, "data");

    public RuleApplierTests()
    {
        Directory.CreateDirectory(Config);
        Directory.CreateDirectory(Data);
        File.WriteAllText(In("maps.cfg"), Cfg);
    }

    public void Dispose() => Directory.Delete(_temp, recursive: true);

    private string In(string name) => Path.Combine(Config, name);
    private string Text(string name = "maps.cfg") => File.ReadAllText(In(name));

    private static SettingRule Must(string key, string value, string file = "maps.cfg") => new(file, "Map", key, value, true, 0);
    private static SettingRule Start(string key, string value, int round = 1) => new("maps.cfg", "Map", key, value, false, round);

    private void Play(params SettingRule[] settings) => Play(settings, []);

    private void Play(SettingRule[] settings, FileRule[] files, string server = "home")
    {
        File.WriteAllText(Path.Combine(Data, "rules.json"), new Rules(Rules.CurrentFormat, settings, files, server).Write());
        new RuleApplier(Config, Data, _log.Add).Apply();
    }

    [Fact]
    public void Must_match_is_written_at_every_start()
    {
        Play(Must("Bosses", "false"));
        Assert.Contains("Bosses = false", Text());

        File.WriteAllText(In("maps.cfg"), Cfg);
        Play(Must("Bosses", "false"));
        Assert.Contains("Bosses = false", Text());
    }

    [Fact]
    public void Starting_value_is_written_once()
    {
        Play(Start("Zoom", "2"));
        Assert.Contains("Zoom = 2", Text());

        File.WriteAllText(In("maps.cfg"), Cfg);
        Play(Start("Zoom", "2"));
        Assert.Equal(Cfg, Text());
    }

    [Fact]
    public void A_higher_round_is_written_again()
    {
        Play(Start("Zoom", "2"));
        Play(Start("Zoom", "3", round: 2));
        Assert.Contains("Zoom = 3", Text());
    }

    [Fact]
    public void A_new_starting_value_with_the_same_round_is_not()
    {
        Play(Start("Zoom", "2"));
        Play(Start("Zoom", "3"));
        Assert.Contains("Zoom = 2", Text());
    }

    [Fact]
    public void Other_settings_stay_byte_for_byte()
    {
        var before = (byte[])[0xEF, 0xBB, 0xBF, .. Encoding.UTF8.GetBytes(Cfg)];
        File.WriteAllBytes(In("maps.cfg"), before);
        Play(Must("Bosses", "false"));
        Assert.Equal([0xEF, 0xBB, 0xBF, .. Encoding.UTF8.GetBytes(Cfg.Replace("Bosses = true", "Bosses = false"))], File.ReadAllBytes(In("maps.cfg")));
    }

    [Fact]
    public void A_file_that_is_right_already_is_not_written()
    {
        var before = DateTime.UtcNow.AddDays(-1);
        File.SetLastWriteTimeUtc(In("maps.cfg"), before);
        Play(Must("Bosses", "true"));
        Assert.Equal(before, File.GetLastWriteTimeUtc(In("maps.cfg")));
    }

    [Fact]
    public void A_missing_cfg_is_made()
    {
        Play(Must("Bosses", "false", "new.cfg"));
        Assert.Equal(("Map", "Bosses", "false"), new CfgText(Text("new.cfg")).Entries.Select(e => (e.Section, e.Key, e.Value)).Single());
    }

    [Fact]
    public void Whole_files_are_copied_and_replaced()
    {
        Directory.CreateDirectory(Path.Combine(Data, "files", "Maps"));
        File.WriteAllText(Path.Combine(Data, "files", "Maps", "a.json"), "{}");
        FileRule[] files = [new("files/Maps/a.json", "Maps/a.json")];

        Play([], files);
        Assert.Equal("{}", Text("Maps/a.json"));

        File.WriteAllText(In("Maps/a.json"), "changed by the player");
        Play([], files);
        Assert.Equal("{}", Text("Maps/a.json"));
        Assert.Equal(["a.json"], Directory.GetFileSystemEntries(In("Maps")).Select(Path.GetFileName));
    }

    [Theory]
    [InlineData("{ damaged")]
    [InlineData("null")]
    [InlineData("{\"Format\":2,\"Settings\":[],\"Files\":[]}")]
    [InlineData("{\"Format\":1}")]
    [InlineData("{\"Format\":1,\"Settings\":[null],\"Files\":[]}")]
    [InlineData("{\"Format\":1,\"Settings\":[{\"File\":\"maps.cfg\",\"Section\":\"Map\",\"Key\":\"Bosses\",\"Always\":true}],\"Files\":[]}")]
    public void Damaged_rules_change_nothing(string rules)
    {
        File.WriteAllText(Path.Combine(Data, "rules.json"), rules);
        new RuleApplier(Config, Data, _log.Add).Apply();
        Assert.Equal(Cfg, Text());
        Assert.Single(_log);
    }

    [Fact]
    public void Missing_rules_change_nothing()
    {
        new RuleApplier(Config, Data, _log.Add).Apply();
        Assert.Equal(Cfg, Text());
    }

    [Theory]
    [InlineData("../x.cfg")]
    [InlineData("a/../../x.cfg")]
    [InlineData("C:/x.cfg")]
    [InlineData("/x.cfg")]
    [InlineData("..\\x.cfg")]
    [InlineData("")]
    public void A_path_outside_the_config_folder_is_ignored(string path)
    {
        File.WriteAllText(Path.Combine(Data, "a.json"), "{}");
        Play([Must("Bosses", "false", path), Must("Zoom", "2")], [new("a.json", path), new(path, "copy.json")]);

        Assert.False(File.Exists(Path.Combine(_temp, "x.cfg")));
        Assert.Equal(["maps.cfg"], Directory.GetFileSystemEntries(Config).Select(Path.GetFileName));
        Assert.Contains("Zoom = 2", Text());
    }

    [Fact]
    public void A_locked_file_is_left_alone_and_the_others_are_done()
    {
        File.WriteAllText(In("a.cfg"), "[Map]\nBosses = true\n");
        using (new FileStream(In("a.cfg"), FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            Play(Must("Bosses", "false", "a.cfg"), Must("Bosses", "false"));

        Assert.Equal("[Map]\nBosses = true\n", Text("a.cfg"));
        Assert.Contains("Bosses = false", Text());
        Assert.Contains(_log, line => line.Contains("a.cfg"));
    }

    [Fact]
    public void A_file_that_is_no_text_is_left_alone()
    {
        byte[] damaged = [0xFF, 0xFE, 0x00, 0x80];
        File.WriteAllBytes(In("maps.cfg"), damaged);
        Play(Must("Bosses", "false"));
        Assert.Equal(damaged, File.ReadAllBytes(In("maps.cfg")));
        Assert.Contains("maps.cfg", Assert.Single(_log));
    }

    [Fact]
    public void A_failed_write_does_not_count_as_received()
    {
        using (new FileStream(In("maps.cfg"), FileMode.Open, FileAccess.ReadWrite, FileShare.None)) Play(Start("Zoom", "2"));
        Play(Start("Zoom", "2"));
        Assert.Contains("Zoom = 2", Text());
    }

    [Fact]
    public void Each_server_gives_its_own_starting_values()
    {
        Play([Start("Zoom", "2")], [], "home");
        Play([Start("Zoom", "3")], [], "friend");
        Assert.Contains("Zoom = 3", Text());

        File.WriteAllText(In("maps.cfg"), Cfg);
        Play([Start("Zoom", "2")], [], "home");
        Assert.Equal(Cfg, Text());
    }

    [Fact]
    public void Starting_values_wait_while_the_received_list_is_locked()
    {
        Play(Start("Zoom", "2"));
        File.WriteAllText(In("maps.cfg"), Cfg);
        using (new FileStream(In("ServerSettings.received.json"), FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            Play(Start("Zoom", "2"), Must("Bosses", "false"));

        Assert.Equal(Cfg.Replace("Bosses = true", "Bosses = false"), Text());
        Assert.Contains(_log, line => line.Contains("ServerSettings.received.json"));
    }

    [Fact]
    public void Starting_values_are_not_repeated_if_the_received_list_is_read_only()
    {
        if (!OperatingSystem.IsWindows()) return; // Root may write it anyway, and the game only runs on Windows.
        Play(Start("Zoom", "2"));
        var list = new FileInfo(In("ServerSettings.received.json")) { IsReadOnly = true };
        try
        {
            Play(Start("Zoom", "3", round: 2));
            Assert.Contains("Zoom = 2", Text());
        }
        finally
        {
            list.IsReadOnly = false;
        }
    }

    [Theory]
    [InlineData("Map", "Bob's")]
    [InlineData("Map", "Size [m]")]
    [InlineData("it's", "Zoom")]
    [InlineData(" Map ", "Zoom")]
    public void A_name_that_BepInEx_refuses_is_never_written(string section, string key)
    {
        // BepInEx would throw on such a file, and the mod would not load.
        Play(new SettingRule("maps.cfg", section, key, "1", true, 0), Must("Bosses", "false"));
        Assert.Equal(Cfg.Replace("Bosses = true", "Bosses = false"), Text());
        Assert.Contains(_log, line => line.Contains(key));
    }

    [Fact]
    public void A_damaged_received_list_starts_empty()
    {
        File.WriteAllText(In("ServerSettings.received.json"), "[{]");
        Play(Start("Zoom", "2"));
        Assert.Contains("Zoom = 2", Text());

        File.WriteAllText(In("maps.cfg"), Cfg);
        Play(Start("Zoom", "2"));
        Assert.Equal(Cfg, Text());
    }
}
