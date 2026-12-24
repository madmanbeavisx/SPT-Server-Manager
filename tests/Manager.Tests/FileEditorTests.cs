using System.Text;
using Manager.Core;
using Manager.Core.Files;
using Manager.Core.Mods;
using Manager.Core.Server;

namespace Manager.Tests;

public sealed class FileEditorTests : IDisposable
{
    private const string Json = "{\n  // How many\n  \"count\": 1,\n}\n";

    private readonly string _temp = Directory.CreateTempSubdirectory("editor-tests-").FullName;
    private readonly ManagerPaths _paths;
    private readonly ModStore _store;
    private readonly ChangeSpy _changed = new();
    private readonly string _configs;
    private readonly string _originals;
    private readonly ConfigOverlay _overlay;
    private readonly FileEditor _editor;

    public FileEditorTests()
    {
        _paths = new ManagerPaths(Path.Combine(_temp, "spt"), Path.Combine(_temp, "data"));
        _store = new ModStore(_paths);
        _configs = Path.Combine(_temp, "configs");
        _originals = Path.Combine(_temp, "originals");
        foreach (var folder in new[] { _paths.UserMods, _paths.DataDir, _configs, _originals }) Directory.CreateDirectory(folder);
        _overlay = new ConfigOverlay(_originals, _configs, Path.Combine(_paths.DataDir, "spt-settings.json"));
        _editor = new FileEditor(_paths,
            [new ServerModArea(_paths), new ClientModArea(_paths, _store, _changed), new SptSettingsArea(_configs, _overlay)]);
    }

    public void Dispose() => Directory.Delete(_temp, true);

    private sealed class ChangeSpy : IModsChanged
    {
        public int Calls;
        public Exception? Error;
        public void ModsChanged(IReadOnlyList<InstalledMod> installed)
        {
            Calls++;
            if (Error is not null) throw Error;
        }
    }

    private string Mod(string path, string content = Json) => Write(Path.Combine(_paths.UserMods, path), Encoding.UTF8.GetBytes(content));

    private static string Write(string file, byte[] content)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        File.WriteAllBytes(file, content);
        return file;
    }

    private string Client(string path, string content)
    {
        _store.Save([new InstalledMod(7, "g", "Client mod", "1", 1, false, [], [], [new InstalledFile(path, "hash")])]);
        return Write(Path.Combine(_paths.ClientFiles(7), path), Encoding.UTF8.GetBytes(content));
    }

    private FileText Change(string path, string text) => _editor.Save(path, text, _editor.Read(path).Version);

    [Fact]
    public void Lists_text_files_by_mod()
    {
        Mod("b/config/deep.yaml");
        Mod("b/config.json");
        Mod("b/b.dll");
        Mod("b/b.deps.json");
        Mod("A/readme.txt");
        Mod("only-code/x.dll");
        Client("BepInEx/plugins/c.cfg", "x=1");
        File.WriteAllText(Path.Combine(_originals, "core.json"), "{}");
        File.WriteAllText(Path.Combine(_originals, "http.json"), "{}");
        foreach (var name in new[] { "core.json", "http.json", "other.json" }) File.WriteAllText(Path.Combine(_configs, name), "{}");

        var groups = _editor.List();

        Assert.Equal(["server A", "server b", "client Client mod", "spt SPT settings"], groups.Select(g => $"{g.Area} {g.Name}"));
        Assert.Equal(["server/b/config.json", "server/b/config/deep.yaml"], groups[1].Files.Select(f => f.Path));
        Assert.Equal(["client/7/BepInEx/plugins/c.cfg"], groups[2].Files.Select(f => f.Path));
        // http.json is set by the manager itself.
        Assert.Equal(["spt/configs/core.json"], groups[3].Files.Select(f => f.Path));
        foreach (var file in groups.SelectMany(g => g.Files)) _editor.Read(file.Path);
    }

    [Fact]
    public void Saves_and_undoes_and_redoes()
    {
        var file = Mod("m/config.json");
        Assert.False(_editor.Read("server/m/config.json").CanUndo);

        var saved = Change("server/m/config.json", "{ \"count\": 2 }");
        Assert.Equal("{ \"count\": 2 }", File.ReadAllText(file));
        Assert.True(saved.CanUndo);

        var undone = _editor.Undo("server/m/config.json", saved.Version);
        Assert.Equal(Json, File.ReadAllText(file));
        _editor.Undo("server/m/config.json", undone.Version);
        Assert.Equal("{ \"count\": 2 }", File.ReadAllText(file));
        Assert.Equal(["config.json"], Directory.GetFiles(Path.GetDirectoryName(file)!).Select(f => Path.GetFileName(f)));
    }

    [Fact]
    public void Saving_the_same_text_keeps_the_undo()
    {
        Mod("m/config.json");
        Change("server/m/config.json", "{}");
        var again = Change("server/m/config.json", "{}");
        Assert.Equal(Json, _editor.Undo("server/m/config.json", again.Version).Text);
    }

    [Fact]
    public void Refuses_when_the_file_changed_meanwhile()
    {
        var file = Mod("m/config.json");
        var opened = _editor.Read("server/m/config.json");
        var saved = _editor.Save("server/m/config.json", "{}", opened.Version);
        File.WriteAllText(file, "{\"by\":\"SPT\"}");

        Assert.Throws<FileChangedException>(() => _editor.Save("server/m/config.json", "{}", opened.Version));
        Assert.Throws<FileChangedException>(() => _editor.Undo("server/m/config.json", saved.Version));
        Assert.Equal("{\"by\":\"SPT\"}", File.ReadAllText(file));
        Assert.False(_editor.Read("server/m/config.json").CanUndo); // It would undo more than the last save.
    }

    [Theory]
    [InlineData("config.json", Json, "{\n  \"count\": 1\n  \"next\": 2\n}", "not valid JSON. Look at line 3")]
    [InlineData("config.yaml", "a: 1\nb: 2\n", "a: 1\nb: [2\n", "not valid YAML")]
    [InlineData("config.yml", "a: 1\n", "a: 1\na: 2\n", "not valid YAML")]
    public void Refuses_typing_mistakes(string name, string good, string bad, string message)
    {
        var file = Mod("m/" + name, good);
        Assert.Contains(message, Assert.Throws<FileRefusedException>(() => Change("server/m/" + name, bad)).Message);
        Assert.Equal(good, File.ReadAllText(file));
    }

    [Fact]
    public void Very_deep_YAML_does_not_crash_the_manager()
    {
        Mod("m/config.yaml", "a: 1\n");
        Assert.Contains("too many levels",
            Assert.Throws<FileRefusedException>(() => Change("server/m/config.yaml", new string('[', 200_000))).Message);
    }

    [Fact]
    public void A_file_that_was_never_valid_can_still_be_saved()
    {
        var file = Mod("m/odd.json", "{ unquoted: 1 }");
        Change("server/m/odd.json", "{ unquoted: 2 }");
        Assert.Equal("{ unquoted: 2 }", File.ReadAllText(file));
    }

    [Fact]
    public void Keeps_line_ends_and_the_byte_order_mark()
    {
        var file = Write(Path.Combine(_paths.UserMods, "m/a.txt"), [0xEF, 0xBB, 0xBF, .. "one\r\ntwo\r\n"u8]);
        Assert.Equal("one\r\ntwo\r\n", _editor.Read("server/m/a.txt").Text);
        Change("server/m/a.txt", "one\nthree é\n");
        Assert.Equal([0xEF, 0xBB, 0xBF, .. "one\r\nthree é\r\n"u8], File.ReadAllBytes(file));
    }

    [Theory]
    [InlineData("")]
    [InlineData("server")]
    [InlineData("server/m")]
    [InlineData("server/m/missing.json")]
    [InlineData("server/m/m.dll")]
    [InlineData("server/../secret.json")]
    [InlineData("server/m/../../secret.json")]
    [InlineData("server/m/..\\..\\secret.json")]
    [InlineData("/server/m/config.json")]
    [InlineData("other/m/config.json")]
    [InlineData("client/9/config.json")]
    [InlineData("spt/configs/http.json")]
    public void Refuses_everything_else(string path)
    {
        Mod("m/config.json");
        Mod("m/m.dll");
        File.WriteAllText(Path.Combine(_paths.UserMods, "..", "secret.json"), "{}");
        File.WriteAllText(Path.Combine(_configs, "http.json"), "{}");
        Assert.Throws<FileRefusedException>(() => _editor.Read(path));
        Assert.Throws<FileRefusedException>(() => _editor.Save(path, "{}", ""));
    }

    [Fact]
    public void Refuses_large_and_binary_files()
    {
        Mod("m/big.json", new string(' ', FileEditor.MaxBytes + 1));
        Write(Path.Combine(_paths.UserMods, "m/latin.txt"), [0x61, 0xE9, 0x62]);
        Mod("m/zero.txt", "a\0b");
        Mod("m/a.txt", "a");
        foreach (var name in new[] { "big.json", "latin.txt", "zero.txt" })
            Assert.Throws<FileRefusedException>(() => _editor.Read("server/m/" + name));
        Assert.Throws<FileRefusedException>(() => Change("server/m/a.txt", new string('a', FileEditor.MaxBytes + 1)));
        Assert.Throws<FileRefusedException>(() => Change("server/m/a.txt", "\ud800"));
    }

    [LinuxFact]
    public void Links_and_pipes_are_neither_listed_nor_opened()
    {
        var secret = Write(Path.Combine(_temp, "secret/config.json"), "{}"u8.ToArray());
        Mod("m/config.json");
        File.CreateSymbolicLink(Path.Combine(_paths.UserMods, "m/link.json"), secret);
        Directory.CreateSymbolicLink(Path.Combine(_paths.UserMods, "m/folder"), Path.GetDirectoryName(secret)!);
        Directory.CreateSymbolicLink(Path.Combine(_paths.UserMods, "linked"), Path.GetDirectoryName(secret)!);
        System.Diagnostics.Process.Start("mkfifo", Path.Combine(_paths.UserMods, "m/pipe.json")).WaitForExit();

        Assert.Equal(["server/m/config.json"], _editor.List().SelectMany(g => g.Files).Select(f => f.Path));
        foreach (var path in new[] { "server/m/link.json", "server/m/folder/config.json", "server/linked/config.json", "server/m/pipe.json" })
        {
            Assert.Throws<FileRefusedException>(() => _editor.Read(path));
            Assert.Throws<FileRefusedException>(() => _editor.Save(path, "[]", ""));
        }
        Assert.Equal("{}", File.ReadAllText(secret));
    }

    [Fact]
    public void Client_files_reach_the_players()
    {
        var file = Client("BepInEx/plugins/c.cfg", "x=1");
        Assert.Null(Change("client/7/BepInEx/plugins/c.cfg", "x=2").Trouble);
        Assert.Equal(1, _changed.Calls);

        _changed.Error = new IOException("The disk is full.");
        var saved = Change("client/7/BepInEx/plugins/c.cfg", "x=3");
        Assert.Equal("The file was saved, but: The disk is full.", saved.Trouble);
        Assert.Equal("x=3", File.ReadAllText(file));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void SPT_settings_survive_a_new_container(bool sptRuns)
    {
        var live = Path.Combine(_configs, "core.json");
        File.WriteAllText(Path.Combine(_originals, "core.json"), """{"a":1,"b":1}""");
        File.WriteAllText(live, """{"a":1,"b":1}""");
        Change("spt/configs/core.json", """{"a":2,"b":1}"""); // Is saved once already.
        _overlay.Apply();
        if (!sptRuns) _overlay.Capture();

        Change("spt/configs/core.json", """{"a":3,"b":1}""");
        if (sptRuns) _overlay.Capture();
        _overlay.Apply();
        Assert.Contains("3", File.ReadAllText(live));

        _overlay.Capture();
        File.WriteAllText(live, """{"a":1,"b":1}""");
        _overlay.Apply();
        Assert.Contains("3", File.ReadAllText(live));
    }
}
