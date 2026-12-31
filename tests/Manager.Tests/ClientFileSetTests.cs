using System.IO.Compression;
using Manager.Core;
using Manager.Core.ClientSettings;
using Manager.Core.Mods;
using Manager.Core.Packs;
using ServerSettings.Shared;

namespace Manager.Tests;

/// <summary>What players get from the installed mods together with the settings for them.</summary>
public sealed class ClientFileSetTests : IDisposable
{
    private const string Maps = "BepInEx/config/maps.cfg";
    private const string Preset = "BepInEx/plugins/SAIN/hard.json";
    private const string Plugin = "BepInEx/plugins/ServerSettings/ServerSettings.dll";
    private const string Patcher = "BepInEx/patchers/ServerSettings/ServerSettings.Patcher.dll";
    private const string RulesFile = "BepInEx/plugins/ServerSettings/rules.json";

    private readonly string _temp = Directory.CreateTempSubdirectory("client-set-").FullName;
    private readonly ManagerPaths _paths;
    private readonly string _program;
    private readonly ClientSettingsStore _store;
    private readonly PlayerPack _pack;
    private readonly ModsChangedGroup _changed;

    public ClientFileSetTests()
    {
        _paths = new ManagerPaths(Path.Combine(_temp, "spt"), Path.Combine(_temp, "data")) { ServedClient = Path.Combine(_temp, "BepInEx") };
        _program = Path.Combine(_temp, "program");
        foreach (var file in new[] { Plugin, Patcher }) Write(Path.Combine(_program, file), "our " + Path.GetFileName(file));
        _store = new ClientSettingsStore(_paths);
        var extras = new ServerSettingsFiles(_store, _paths, _program);
        _pack = new PlayerPack(_paths, extras);
        _changed = new ModsChangedGroup(new PackRebuilder(_pack), new ServedClientFiles(_paths, extras));
    }

    public void Dispose() => Directory.Delete(_temp, true);

    private static void Write(string file, string text)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        File.WriteAllText(file, text);
    }

    private InstalledMod Sain(string version, params string[] files)
    {
        foreach (var file in files) Write(Path.Combine(_paths.ClientFiles(1), file), version);
        return new InstalledMod(1, "sain", "SAIN", version, 1, false, [], [], files.Select(f => new InstalledFile(f, "hash")).ToList());
    }

    private void Choose(string path, string text, bool send = false, params SettingChoice[] choices) =>
        _store.Save(path, _store.Put(path, text).Version, text, choices, send);

    private static SettingChoice Must(string key) => new("Map", key, Choice.Must, 0);

    private Dictionary<string, string> Zip()
    {
        using var zip = ZipFile.OpenRead(_pack.File);
        return zip.Entries.ToDictionary(e => e.FullName, e =>
        {
            using var reader = new StreamReader(e.Open());
            return reader.ReadToEnd();
        });
    }

    /// <summary>The files players get. Checks that both ways to send them have the same ones.</summary>
    private Dictionary<string, string> Sent(params InstalledMod[] mods)
    {
        _changed.ModsChanged(mods);
        var packed = File.Exists(_pack.File) ? Zip().Where(f => f.Key.StartsWith("BepInEx/")).ToDictionary() : [];
        var root = _paths.ServedClient!;
        var served = !Directory.Exists(root) ? [] : Directory.GetFiles(root, "*", SearchOption.AllDirectories)
            .ToDictionary(f => "BepInEx/" + Path.GetRelativePath(root, f).Replace('\\', '/'), File.ReadAllText);
        Assert.Equal(served.OrderBy(f => f.Key, StringComparer.OrdinalIgnoreCase).Select(f => (f.Key.ToLowerInvariant(), f.Value)),
            packed.OrderBy(f => f.Key, StringComparer.OrdinalIgnoreCase).Select(f => (f.Key.ToLowerInvariant(), f.Value)));
        return packed;
    }

    [Fact]
    public void Extras_are_in_the_pack_and_the_served_folder()
    {
        Choose(Maps, "[Map]\nBosses = false\n", choices: Must("Bosses"));
        Choose("BepInEx/config/SAIN/own.json", "{}", send: true);
        Choose(Preset, "{ }", send: true);

        var sent = Sent(Sain("1", "BepInEx/plugins/SAIN/sain.dll"));

        Assert.Equal([Patcher, "BepInEx/plugins/SAIN/hard.json", "BepInEx/plugins/SAIN/sain.dll",
            "BepInEx/plugins/ServerSettings/files/SAIN/own.json", RulesFile, Plugin], sent.Keys.Order(StringComparer.OrdinalIgnoreCase));
        var rules = Rules.Read(sent[RulesFile])!;
        Assert.Equal(("Bosses", "false"), rules.Settings.Select(s => (s.Key, s.Value)).Single());
        Assert.Equal(new FileRule("files/SAIN/own.json", "SAIN/own.json"), rules.Files.Single());
        Assert.Contains("Server Settings", Zip()["MODS.txt"]);
        Assert.Contains("SAIN 1", Zip()["MODS.txt"]);
    }

    [Theory]
    [InlineData("BepInEx/plugins/SAIN/hard.json")]
    [InlineData("BepInEx/Plugins/sain/HARD.json")]
    public void An_extra_replaces_the_mods_file_once(string spelling)
    {
        Choose(Preset, "ours", send: true);
        Assert.Equal(["ours"], Sent(Sain("1", spelling)).Values);
    }

    [Fact]
    public void It_still_does_after_the_mod_is_updated_or_removed()
    {
        Choose(Preset, "ours", send: true);
        Sent(Sain("1", Preset));
        Assert.Equal(["ours"], Sent(Sain("2", Preset)).Values);
        Assert.Equal(["ours"], Sent().Values);
    }

    [Fact]
    public void The_mods_file_comes_back_when_the_extra_is_gone()
    {
        Choose(Preset, "ours", send: true);
        var mod = Sain("1", Preset);
        Sent(mod);
        _store.Remove(Preset, _store.Read(Preset).Version);
        Assert.Equal(["1"], Sent(mod).Values);
        Assert.False(Zip().ContainsKey("REMOVE-THESE-FILES.txt"));
    }

    [Fact]
    public void With_nothing_chosen_no_plugin_is_sent()
    {
        _store.Put(Maps, "[Map]\nBosses = false\n");
        _store.Put(Preset, "{}");
        Assert.Empty(Sent());
        Assert.False(File.Exists(_pack.File));
    }

    [Fact]
    public void Only_plugin_files_are_chosen_then_no_plugin_is_sent()
    {
        Choose(Preset, "ours", send: true);
        Assert.Equal([Preset], Sent().Keys);
    }

    [Fact]
    public void When_the_last_choice_goes_the_pack_says_to_delete_the_plugin()
    {
        Choose(Maps, "[Map]\nBosses = false\n", choices: Must("Bosses"));
        Sent();
        Choose(Maps, "[Map]\nBosses = false\n");
        Assert.Empty(Sent());

        var remove = Zip()["REMOVE-THESE-FILES.txt"];
        foreach (var file in new[] { Plugin, Patcher, RulesFile }) Assert.Contains(file, remove);
    }

    [Fact]
    public void A_value_that_is_the_players_own_is_nowhere_in_the_pack()
    {
        const string secret = "not for everyone";
        Choose(Maps, $"[Map]\nBosses = false\nPassword = {secret}\n", choices: Must("Bosses"));
        _store.Put("BepInEx/config/SAIN/own.json", $"\"{secret}\"");

        Assert.All(Sent(), file => Assert.DoesNotContain(secret, file.Value));
        Assert.All(Zip(), file => Assert.DoesNotContain(secret, file.Value + file.Key));
    }

    [Fact]
    public void A_missing_program_is_an_error()
    {
        Choose(Maps, "[Map]\nBosses = false\n", choices: Must("Bosses"));
        File.Delete(Path.Combine(_program, Patcher));
        var error = Assert.ThrowsAny<IOException>(() => _changed.ModsChanged([]));
        Assert.Equal("The Server Settings plugin is missing from this copy of the manager.", error.Message);
    }

    [Fact]
    public void Nothing_is_written_again_if_nothing_changed()
    {
        Choose(Maps, "[Map]\nBosses = false\n", choices: Must("Bosses"));
        Sent();
        var served = Path.Combine(_paths.ServedClient!, "plugins", "ServerSettings", "rules.json");
        var before = DateTime.UtcNow.AddDays(-1);
        File.SetLastWriteTimeUtc(served, before);
        Sent();
        Assert.Equal(before, File.GetLastWriteTimeUtc(served));
    }
}
