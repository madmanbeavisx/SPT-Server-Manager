using System.IO.Compression;
using System.Text.Json.Nodes;
using Manager.Core;
using Manager.Core.Archives;
using Manager.Core.ClientSettings;
using Manager.Core.Headless;
using Manager.Core.Mods;
using Manager.Core.NarcoNet;
using ServerSettings.Shared;

namespace Manager.Tests;

public sealed class HeadlessPreparationTests : IDisposable
{
    private const string Plugins = "BepInEx/plugins/", Config = "BepInEx/config/";
    private const string Headless = Plugins + "Fika/Fika.Headless.dll";

    private readonly string _temp = Directory.CreateTempSubdirectory("headless-mods-").FullName;
    private readonly ManagerPaths _paths;
    private readonly ClientSettingsStore _settings;
    private readonly ModStore _mods;
    private readonly GameCopy _copy;
    private readonly ClientFolder _folder;
    private readonly string _plugin;
    private readonly HeadlessClient _client = new(Guid.NewGuid(), "6b37b5b5ee4db28cb827fef0",
        new HeadlessSettings("Host", HeadlessPlaceKind.Windows, 25570, "10.0.0.5", true, 90, true, 5));

    public HeadlessPreparationTests()
    {
        _paths = new ManagerPaths(Path.Combine(_temp, "spt"), Path.Combine(_temp, "data")) { ServedClient = Path.Combine(_temp, "BepInEx") };
        Directory.CreateDirectory(_paths.DataDir);
        _settings = new ClientSettingsStore(_paths);
        _mods = new ModStore(_paths);
        _copy = new GameCopy(Path.Combine(_temp, "headless"), _ => new Drive("NTFS", long.MaxValue));
        _folder = new ClientFolder(_copy, _client.Id);
        Write(Path.Combine(_copy.Base, Plugins, "sptushonka", "core.dll"), "spt");
        Write(Path.Combine(_folder.Folder, Plugins, "sptushonka", "core.dll"), "spt");
        _plugin = Write(Path.Combine(_temp, "kept", "Fika.Headless.dll"), "headless");
    }

    public void Dispose() => LinkSafeFiles.Delete(_temp);

    private static string Write(string file, string text)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        File.WriteAllText(file, text);
        return file;
    }

    private InstalledMod Mod(int id, string name, params string[] files)
    {
        foreach (var file in files) Write(Path.Combine(_paths.ClientFiles(id), file), name);
        return new InstalledMod(id, name, name, "1", 1, false, [], [], files.Select(file => new InstalledFile(file, "hash")).ToList());
    }

    private void Prepare(IReadOnlyList<InstalledMod> mods, params int[] skip)
    {
        _mods.Save(mods);
        new ClientPreparation(_paths, _settings, new SyncSettings(_paths, _mods)).Prepare(_client, _folder, mods, skip, _plugin);
    }

    private string In(string path) => Path.Combine(_folder.Folder, path);

    private string[] PluginFiles() => Directory.EnumerateFiles(In(Plugins), "*", SearchOption.AllDirectories)
        .Select(file => Path.GetRelativePath(_folder.Folder, file).Replace('\\', '/')).Order(StringComparer.Ordinal).ToArray();

    private string? Value(string file, string section, string key) =>
        new CfgText(File.ReadAllText(In(Config + file))).Entries.SingleOrDefault(e => e.Section == section && e.Key == key)?.Value;

    private void NarcoNet(string config)
    {
        Write(Path.Combine(_paths.UserMods, "NarcoNet", "config.yaml"), config);
        File.Copy(typeof(HeadlessPreparationTests).Assembly.Location, Path.Combine(_paths.UserMods, "NarcoNet", "NarcoNet.Server.dll"));
    }

    [Fact]
    public void Gets_the_servers_client_mods()
    {
        Prepare([Mod(1, "SAIN", Plugins + "SAIN/SAIN.dll", "BepInEx/patchers/sain.dll")]);
        Assert.Equal([Headless, Plugins + "SAIN/SAIN.dll", Plugins + "sptushonka/core.dll"], PluginFiles());
        Assert.Equal("SAIN", File.ReadAllText(In("BepInEx/patchers/sain.dll")));
        Assert.Equal("headless", File.ReadAllText(In(Headless)));
    }

    [Fact]
    public void A_removed_mod_goes_away()
    {
        var (stays, goes) = (Mod(1, "SAIN", Plugins + "SAIN/SAIN.dll"), Mod(2, "HUD", Plugins + "HUD/hud.dll", "BepInEx/patchers/hud.dll"));
        Prepare([stays, goes]);
        Write(In(Plugins + "SAIN/old.json"), "x");
        Prepare([stays]);
        Assert.Equal([Headless, Plugins + "SAIN/SAIN.dll", Plugins + "sptushonka/core.dll"], PluginFiles());
        Assert.False(Directory.Exists(In(Plugins + "HUD")));
        Assert.False(File.Exists(In("BepInEx/patchers/hud.dll")));
    }

    [Fact]
    public void An_updated_mod_is_replaced()
    {
        Prepare([Mod(1, "SAIN", Plugins + "SAIN/SAIN.dll")]);
        Write(Path.Combine(_paths.ClientFiles(1), Plugins, "SAIN", "SAIN.dll"), "SAIN, but newer");
        Prepare([_mods.Load()[0]]);
        Assert.Equal("SAIN, but newer", File.ReadAllText(In(Plugins + "SAIN/SAIN.dll")));
    }

    [Theory]
    [InlineData("skipped")]
    [InlineData("held back")]
    [InlineData("NarcoNet itself")]
    public void Leaves_out(string what)
    {
        var (sain, hud) = (Mod(1, "SAIN", Plugins + "SAIN/SAIN.dll"), Mod(2, "HUD", what == "NarcoNet itself"
            ? [Plugins + "MadManBeavis-NarcoNet/NarcoNet.dll", "BepInEx/patchers/MadManBeavis-NarcoNet/NarcoNet.Patcher.dll"] : [Plugins + "HUD/hud.dll"]));
        if (what == "held back")
            NarcoNet("syncPaths:\n  - BepInEx/plugins\n  - BepInEx/patchers\nexclusions: []\nprofiles:\n  headless:\n    exclusions:\n      add:\n        - BepInEx/plugins/HUD\n");
        Prepare([sain, hud], what == "skipped" ? [2] : []);
        Assert.Equal([Headless, Plugins + "SAIN/SAIN.dll", Plugins + "sptushonka/core.dll"], PluginFiles());
        Assert.False(Directory.Exists(In("BepInEx/patchers/MadManBeavis-NarcoNet")));
    }

    [Fact]
    public void Fika_is_never_left_out()
    {
        NarcoNet("syncPaths: []\nexclusions: []\n");
        Prepare([Mod(3, "Fika", Plugins + "Fika/Fika.Core.dll") with { BuiltIn = true }], 3);
        Assert.Contains(Plugins + "Fika/Fika.Core.dll", PluginFiles());
    }

    [Fact]
    public void Writes_the_settings_and_keeps_the_others()
    {
        Write(In(Config + "com.fika.headless.cfg"), "[Headless]\n\n## Rate\nUpdate Rate = 60\nDestroy Graphics = false\n");
        Write(In(Config + "com.fika.core.cfg"), "[Network]\nForce IP = \nUDP Port = 25565\nUse UPnP = true\n");
        Prepare([]);
        Assert.Equal(("90", "5", "true", "false"), (Value("com.fika.headless.cfg", "Headless", "Update Rate"), Value("com.fika.headless.cfg", "Headless", "RAM Clean Interval"),
            Value("com.fika.headless.cfg", "Headless", "Bot sleeping"), Value("com.fika.headless.cfg", "Headless", "Destroy Graphics")));
        Assert.Equal(("10.0.0.5", "25570", "true"), (Value("com.fika.core.cfg", "Network", "Force IP"), Value("com.fika.core.cfg", "Network", "UDP Port"),
            Value("com.fika.core.cfg", "Network", "Use UPnP")));
    }

    [Fact]
    public void Makes_missing_settings_files()
    {
        Prepare([]);
        Assert.Equal("90", Value("com.fika.headless.cfg", "Headless", "Update Rate"));
        Assert.Equal("25570", Value("com.fika.core.cfg", "Network", "UDP Port"));
        Assert.Equal("false", Value("BepInEx.cfg", "Logging.Console", "Enabled"));
        Assert.Equal(1, (int)JsonNode.Parse(File.ReadAllText(In("SPT_Runtime/user/sptRegistry/registry.json")))!["seasons_intro_shown"]!);
    }

    [Fact]
    public void Keeps_other_registry_values()
    {
        var file = Write(In("SPT_Runtime/user/sptRegistry/registry.json"), """{"mine":5}""");
        Prepare([]);
        var json = JsonNode.Parse(File.ReadAllText(file))!;
        Assert.Equal((5, 1), ((int)json["mine"]!, (int)json["seasons_intro_shown"]!));
    }

    [Fact]
    public void A_mods_own_settings_file_is_only_a_start()
    {
        var mod = Mod(1, "SAIN", Plugins + "SAIN/SAIN.dll", Config + "sain.cfg");
        Prepare([mod]);
        Assert.Equal("SAIN", File.ReadAllText(In(Config + "sain.cfg")));
        Write(In(Config + "sain.cfg"), "changed by the client");
        Prepare([mod]);
        Assert.Equal("changed by the client", File.ReadAllText(In(Config + "sain.cfg")));
    }

    [Fact]
    public void Gets_the_settings_chosen_for_everyone()
    {
        var mod = Mod(1, "SAIN", Plugins + "SAIN/SAIN.dll", Plugins + "SAIN/hard.json");
        const string cfg = "[Bots]\nHard = true\nColor = red\n", fika = "[Network]\nUDP Port = 25565\n";
        Choose(Config + "sain.cfg", cfg, false, new SettingChoice("Bots", "Hard", Choice.Must, 0));
        Choose(Config + "com.fika.core.cfg", fika, false, new SettingChoice("Network", "UDP Port", Choice.Must, 0));
        Choose(Plugins + "SAIN/hard.json", "ours", true);
        Prepare([mod]);
        Assert.Equal(("true", null), (Value("sain.cfg", "Bots", "Hard"), Value("sain.cfg", "Bots", "Color")));
        Assert.Equal("ours", File.ReadAllText(In(Plugins + "SAIN/hard.json")));
        Assert.Equal("25570", Value("com.fika.core.cfg", "Network", "UDP Port"));
    }

    private void Choose(string path, string text, bool send, params SettingChoice[] choices) =>
        _settings.Save(path, _settings.Put(path, text).Version, text, choices, send);

    private static byte[] Archive(string content)
    {
        using var stream = new MemoryStream();
        using (var zip = new ZipArchive(stream, ZipArchiveMode.Create, leaveOpen: true))
        using (var entry = new StreamWriter(zip.CreateEntry(Headless).Open()))
            entry.Write(content);
        return stream.ToArray();
    }

    private HeadlessPlugin Plugin(FakeGitHub gitHub) =>
        new(gitHub, new ModArchive([new ZipArchiveReader()]), Path.Combine(_temp, "plugin"));

    [Fact]
    public async Task Gets_the_newest_plugin_and_keeps_it()
    {
        var gitHub = new FakeGitHub(_paths);
        gitHub.Release("project-fika/Fika-Headless", "v2.0.0", ("Fika.Headless.2.0.0.zip", Archive("two")));
        Assert.Equal("two", File.ReadAllText(await Plugin(gitHub).EnsureAsync(default)));
        gitHub.DownloadTrouble = "Nothing should be downloaded.";
        Assert.Equal("two", File.ReadAllText(await Plugin(gitHub).EnsureAsync(default)));
        gitHub.DownloadTrouble = null;
        gitHub.Release("project-fika/Fika-Headless", "v2.0.1", ("Fika.Headless.2.0.1.zip", Archive("three")));
        Assert.Equal("three", File.ReadAllText(await Plugin(gitHub).EnsureAsync(default)));
        Assert.Empty(Directory.GetFiles(_paths.Uploads));
    }

    [Fact]
    public async Task Uses_the_kept_plugin_when_GitHub_is_away()
    {
        var gitHub = new FakeGitHub(_paths);
        gitHub.Release("project-fika/Fika-Headless", "v2.0.0", ("Fika.Headless.2.0.0.zip", Archive("two")));
        await Plugin(gitHub).EnsureAsync(default);
        gitHub.Down = "GitHub is away.";
        Assert.Equal("two", File.ReadAllText(await Plugin(gitHub).EnsureAsync(default)));
    }

    [Fact]
    public async Task Says_so_when_there_is_no_plugin_at_all()
    {
        var error = await Assert.ThrowsAsync<HeadlessRefusedException>(
            () => Plugin(new FakeGitHub(_paths) { Down = "GitHub is away." }).EnsureAsync(default));
        Assert.Contains("GitHub is away.", error.Message);
    }
}
