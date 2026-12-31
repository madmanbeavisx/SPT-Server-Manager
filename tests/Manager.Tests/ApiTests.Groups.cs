using System.Net;
using System.Text.Json;
using Manager.Core.Mods;

namespace Manager.Tests;

/// <summary>Groups, F12 and settings through NarcoNet, as the page uses them.</summary>
public sealed partial class ApiTests
{
    private const string MapId = "BepInEx/plugins/Maps", AdminId = "0123456789abcdef01234567";
    private const string GroupYaml = "syncPaths:\n  - BepInEx/plugins\n  - BepInEx/patchers\nprofiles:\n  admin:\n    fikaAdmins: true\n";

    private async Task<(ManagerApp App, string Folder)> AppWithGroupsAsync(string? yaml = GroupYaml, string version = "2.2.0")
    {
        var app = await SettingsAppAsync();
        var folder = Path.Combine(app.Paths.UserMods, "NarcoNet-Server");
        NarcoNetDll.Put(folder, version);
        if (yaml is not null) File.WriteAllText(Path.Combine(folder, "config.yaml"), yaml);
        return (app, folder);
    }

    private static async Task<ManagerApp.Answer> ChangeSettingsAsync(ManagerApp app, string path, object? choices = null, object? values = null,
        string? group = null, string? menu = null, string? file = null)
    {
        var opened = (await OpenSettingsAsync(app, path)).Json;
        return await app.PostAsync("client-settings/save", new
        {
            path, version = Text(opened, "version"), text = Text(opened, "text"), choices, values, group, menu, file,
        });
    }

    private static async Task<JsonElement> GroupAsync(ManagerApp app, string path) =>
        (await app.GetAsync("client-settings/file?group=admin&path=" + Uri.EscapeDataString(path))).Json;

    private static object[] Pick(string key, string choice, string? menu = null) => [new { section = "Map", key, choice, menu }];

    [Fact]
    public async Task A_setting_differs_for_a_group()
    {
        var (app, folder) = await AppWithGroupsAsync();
        var list = await PutSettingsAsync(app, MapsCfg, "com.maps.cfg");
        Assert.Equal(("ready", "admin"), (Text(list, "narcoNetState"), Items(list, "groups").Single().GetString()));
        Assert.Equal(HttpStatusCode.OK, (await ChangeSettingsAsync(app, MapsPath, Pick("Bosses", "must"))).Code);

        var saved = await ChangeSettingsAsync(app, MapsPath, Pick("Bosses", "start", "shown"),
            new[] { new { section = "Map", key = "Bosses", value = "false" } }, "admin");
        Assert.True(saved.Code == HttpStatusCode.OK, saved.Json.ToString());
        Assert.Equal("admin", Text(saved.Json, "group"));

        var settings = Items(await GroupAsync(app, MapsPath), "settings").ToList();
        Assert.Equal(("false", "start", "shown"), (Text(settings[0], "value"), Text(settings[0], "choice"), Text(settings[0], "menu")));
        var everyone = settings[0].GetProperty("everyone");
        Assert.Equal(("true", "must", "auto"), (Text(everyone, "value"), Text(everyone, "choice"), Text(everyone, "menu")));
        Assert.Equal(("same", "same"), (Text(settings[1], "choice"), Text(settings[1], "menu")));

        var yaml = File.ReadAllText(Path.Combine(folder, "settings.yaml"));
        Assert.Contains("\"Bosses\": { value: \"true\", rule: locked }", yaml);
        Assert.Contains("\"Bosses\": { value: \"false\", rule: start, round: 2, f12: shown }", yaml);
        list = (await app.GetAsync("client-settings")).Json;
        Assert.Equal("ours", Text(list, "narcoNetState"));
        Assert.Equal("admin", Items(Items(list, "files").Single(), "groups").Single().GetString());
        Assert.DoesNotContain((await PackAsync(app)).Keys, name => name.Contains("ServerSettings"));

        // Again for the group, and back to the same as everyone.
        var again = await app.PostAsync("client-settings/again", new { path = MapsPath, version = Text(saved.Json, "version"), section = "Map", key = "Bosses", group = "admin" });
        Assert.Equal(3, Items(again.Json, "settings").First().GetProperty("round").GetInt32());
        await ChangeSettingsAsync(app, MapsPath, Pick("Bosses", "same", "same"), group: "admin", menu: "same");
        Assert.DoesNotContain("admin", File.ReadAllText(Path.Combine(folder, "settings.yaml")));
    }

    [Fact]
    public async Task What_a_group_may_not_change_is_refused()
    {
        var (app, _) = await AppWithGroupsAsync();
        await PutSettingsAsync(app, MapsCfg, "com.maps.cfg");
        var version = Text((await OpenSettingsAsync(app, MapsPath)).Json, "version");
        var other = await app.PostAsync("client-settings/save", new { path = MapsPath, version, text = MapsCfg.Replace("Level = 1", "Level = 2"), group = "admin" });
        Assert.Equal(HttpStatusCode.UnprocessableEntity, other.Code);
        Assert.Contains("same for all groups", other.Message);
        var wrong = await ChangeSettingsAsync(app, MapsPath, Pick("Level", "must"), new[] { new { section = "Map", key = "Level", value = "9" } }, "admin");
        Assert.Contains("0 to 3", wrong.Message);
        Assert.Equal(HttpStatusCode.BadRequest, (await ChangeSettingsAsync(app, MapsPath, Pick("Level", "same"))).Code);
        Assert.Equal(HttpStatusCode.BadRequest, (await ChangeSettingsAsync(app, MapsPath, Pick("Level", "own", "x"))).Code);
        Assert.Equal(HttpStatusCode.BadRequest, (await ChangeSettingsAsync(app, MapsPath, file: "x")).Code);
    }

    [Fact]
    public async Task The_menu_is_chosen_for_a_setting_and_for_a_file()
    {
        var (app, folder) = await AppWithGroupsAsync();
        await PutSettingsAsync(app, MapsCfg, "com.maps.cfg");
        var saved = (await ChangeSettingsAsync(app, MapsPath, Pick("Level", "own", "greyed"), menu: "hidden")).Json;
        Assert.Equal(("hidden", "greyed"), (Text(saved, "menu"), Text(Items(saved, "settings").Last(), "menu")));
        Assert.Contains("f12: hidden", File.ReadAllText(Path.Combine(folder, "settings.yaml")));

        // A page that knows nothing about F12 takes nothing away.
        saved = (await ChangeSettingsAsync(app, MapsPath, Pick("Level", "own"))).Json;
        Assert.Equal(("hidden", "greyed"), (Text(saved, "menu"), Text(Items(saved, "settings").Last(), "menu")));
        saved = (await ChangeSettingsAsync(app, MapsPath, Pick("Level", "own", "auto"), menu: "auto")).Json;
        Assert.Equal(("auto", "auto"), (Text(saved, "menu"), Text(Items(saved, "settings").Last(), "menu")));
    }

    [Fact]
    public async Task A_whole_file_is_sent_once_and_again()
    {
        var (app, folder) = await AppWithGroupsAsync();
        await PutSettingsAsync(app, "{}", "own.json", "BepInEx/config");
        await PutSettingsAsync(app, "{}", "all.json", "BepInEx/config");
        const string first = "BepInEx/config/own.json";

        var saved = await ChangeSettingsAsync(app, first, file: "once");
        Assert.Equal(("once", JsonValueKind.Null), (Text(saved.Json, "file"), saved.Json.GetProperty("trouble").ValueKind));
        var config = Path.Combine(folder, "config.yaml");
        Assert.Contains("firstTime:", File.ReadAllText(config));

        var again = await app.PostAsync("client-settings/again", new { path = first, version = Text(saved.Json, "version") });
        Assert.Equal(HttpStatusCode.OK, again.Code);
        Assert.Contains("round: 2", File.ReadAllText(config));

        saved = await ChangeSettingsAsync(app, first, group: "admin", file: "always");
        Assert.Equal(("always", "once"), (Text(saved.Json, "file"), Text(saved.Json.GetProperty("everyone"), "file")));
        Assert.Equal("once", Text(Items((await app.GetAsync("client-settings")).Json, "files").Last(), "file"));

        Assert.Equal(HttpStatusCode.OK, (await app.PostAsync("client-settings/remove", new { path = first, version = Text(saved.Json, "version") })).Code);
        Assert.DoesNotContain("own.json", File.ReadAllText(config));
    }

    [Fact]
    public async Task A_refused_change_of_config_yaml_is_told()
    {
        var (app, _) = await AppWithGroupsAsync(GroupYaml + "exclusions:\n  - \"**/*.json\"\n");
        await PutSettingsAsync(app, "{}", "own.json", "BepInEx/config");
        var saved = await ChangeSettingsAsync(app, "BepInEx/config/own.json", file: "always");
        Assert.Equal((HttpStatusCode.OK, "always"), (saved.Code, Text(saved.Json, "file")));
        Assert.Contains("Never send", Text(saved.Json, "trouble"));
    }

    [Fact]
    public async Task A_hand_written_file_is_named_and_replaced()
    {
        var (app, folder) = await AppWithGroupsAsync();
        var file = Path.Combine(folder, "settings.yaml");
        File.WriteAllText(file, "# mine\n");
        await PutSettingsAsync(app, MapsCfg, "com.maps.cfg");
        await ChangeSettingsAsync(app, MapsPath, Pick("Bosses", "must"));
        Assert.Equal("blocked", Text((await app.GetAsync("client-settings")).Json, "narcoNetState"));
        Assert.Equal("# mine\n", File.ReadAllText(file));

        var done = (await app.PostAsync("client-settings/replace-handwritten")).Json;
        Assert.Equal("# mine\n", File.ReadAllText(Path.Combine(app.Paths.ClientSettings, Text(done, "kept"))));
        Assert.Contains("rule: locked", File.ReadAllText(file));
        Assert.Equal("ours", Text((await app.GetAsync("client-settings")).Json, "narcoNetState"));
    }

    [Theory]
    [InlineData("2.2.0", null, "waiting")]
    [InlineData("2.1.0", GroupYaml, "old")]
    public async Task The_page_knows_what_NarcoNet_can_do(string version, string? yaml, string state)
    {
        var (app, folder) = await AppWithGroupsAsync(yaml, version);
        var list = (await app.GetAsync("client-settings")).Json;
        Assert.Equal(state, Text(list, "narcoNetState"));
        Assert.Empty(Items(list, "groups"));
        Directory.Delete(folder, true);
        Assert.Equal("none", Text((await app.GetAsync("client-settings")).Json, "narcoNetState"));
    }

    [Fact]
    public async Task A_group_that_does_not_exist_is_refused()
    {
        var (app, folder) = await AppWithGroupsAsync();
        await PutSettingsAsync(app, MapsCfg, "com.maps.cfg");
        Assert.Equal(HttpStatusCode.UnprocessableEntity, (await app.GetAsync("client-settings/file?group=x&path=" + MapsPath)).Code);
        Assert.Contains("no group x", (await ChangeSettingsAsync(app, MapsPath, Pick("Level", "must"), group: "x")).Message);

        // What was chosen for one that is gone can be forgotten.
        await ChangeSettingsAsync(app, MapsPath, Pick("Level", "must"), group: "admin");
        File.WriteAllText(Path.Combine(folder, "config.yaml"), GroupYaml.Replace("admin", "crew"));
        var opened = (await OpenSettingsAsync(app, MapsPath)).Json;
        Assert.Equal("admin", Items(opened, "goneGroups").Single().GetString());
        var forgotten = await ChangeSettingsAsync(app, MapsPath, group: "admin", menu: "same");
        Assert.True(forgotten.Code == HttpStatusCode.OK, forgotten.Json.ToString());
        Assert.Empty(Items(forgotten.Json, "goneGroups"));
    }

    [Fact]
    public async Task A_suggestion_is_not_saved_by_itself()
    {
        var (app, folder) = await AppWithGroupsAsync();
        const string cfg = "[Map]\n# Setting type: KeyboardShortcut\nOpen = M\n\n# Setting type: Boolean\nBosses = true\n";
        await PutSettingsAsync(app, cfg, "com.maps.cfg");
        await ChangeSettingsAsync(app, MapsPath, new object[] { new { section = "Map", key = "Open", choice = "must" }, new { section = "Map", key = "Bosses", choice = "must" } });
        var yaml = File.ReadAllText(Path.Combine(folder, "settings.yaml"));

        var opened = Items((await OpenSettingsAsync(app, MapsPath)).Json, "settings").ToList();
        Assert.Equal("keys", Text(opened[0], "personal"));
        Assert.Equal(JsonValueKind.Null, opened[1].GetProperty("personal").ValueKind);
        await ChangeSettingsAsync(app, MapsPath, opened.Select(s => new { section = Text(s, "section"), key = Text(s, "key"), choice = Text(s, "choice"), menu = Text(s, "menu") }));
        Assert.Equal(yaml, File.ReadAllText(Path.Combine(folder, "settings.yaml")));
    }

    // ---- The NarcoNet tab ----

    private static async Task<ManagerApp.Answer> ChangeSyncAsync(ManagerApp app, Func<string, object> change) =>
        await app.PostAsync("sync/change", change(Text((await app.GetAsync("sync")).Json, "version")));

    [Fact]
    public async Task Groups_are_added_changed_and_removed()
    {
        var (app, _) = await AppWithGroupsAsync("syncPaths:\n  - BepInEx/plugins\n");
        Assert.True((await app.GetAsync("sync")).Json.GetProperty("hasGroups").GetBoolean());
        var added = await ChangeSyncAsync(app, version => new { version, action = "add-group", name = "crew", members = new[] { AdminId } });
        var group = Items(added.Json, "groups").Single();
        Assert.Equal(("crew", false, AdminId), (Text(group, "name"), group.GetProperty("fikaAdmins").GetBoolean(), Items(group, "members").Single().GetString()));

        var changed = await ChangeSyncAsync(app, version => new { version, action = "change-group", name = "crew", fikaAdmins = true, members = Array.Empty<string>() });
        Assert.True(Items(changed.Json, "groups").Single().GetProperty("fikaAdmins").GetBoolean());
        Assert.Equal(HttpStatusCode.UnprocessableEntity, (await ChangeSyncAsync(app, version => new { version, action = "add-group", name = "none" })).Code);
        Assert.Empty(Items((await ChangeSyncAsync(app, version => new { version, action = "remove-group", name = "crew" })).Json, "groups"));
    }

    [Fact]
    public async Task Giving_a_mod_to_a_group_makes_the_pack_again()
    {
        var (app, _) = await AppWithGroupsAsync();
        const string file = MapId + "/presets/a.txt";
        await ChangeSyncAsync(app, version => new { version, action = "sending", mod = MapId, value = "everyone" });
        await PutSettingsAsync(app, MapsCfg, "com.maps.cfg"); // Makes the pack.
        Assert.Contains(file, (await PackAsync(app)).Keys);

        var given = await ChangeSyncAsync(app, version => new { version, action = "sending", mod = MapId, value = "group", group = "admin" });
        Assert.Equal("admin", Text(Items(given.Json, "mods").Single(mod => Text(mod, "id") == MapId), "group"));
        Assert.DoesNotContain(file, (await PackAsync(app)).Keys);

        var undone = await app.PostAsync("sync/undo", new { version = Text(given.Json, "version") });
        Assert.Equal(HttpStatusCode.OK, undone.Code);
        Assert.Contains(file, (await PackAsync(app)).Keys);
    }

    [Fact]
    public async Task So_does_editing_the_file()
    {
        var (app, _) = await AppWithGroupsAsync();
        await PutSettingsAsync(app, MapsCfg, "com.maps.cfg");
        const string path = "server/NarcoNet-Server/config.yaml";
        var opened = (await app.GetAsync("files/text?path=" + path)).Json;
        var saved = await app.PostAsync("files/save", new { path, version = Text(opened, "version"), text = GroupYaml + $"    only:\n      - {MapId}\n" });
        Assert.True(saved.Code == HttpStatusCode.OK, saved.Json.ToString());
        Assert.DoesNotContain(MapId + "/presets/a.txt", (await PackAsync(app)).Keys);
    }

    [Fact]
    public async Task An_older_NarcoNet_refuses_groups()
    {
        var (app, _) = await AppWithGroupsAsync("syncPaths:\n  - BepInEx/plugins\n", "2.1.0");
        Assert.False((await app.GetAsync("sync")).Json.GetProperty("hasGroups").GetBoolean());
        foreach (var change in new Func<string, object>[]
        {
            version => new { version, action = "add-group", name = "crew", fikaAdmins = true },
            version => new { version, action = "sending", mod = MapId, value = "group", group = "crew" },
        })
            Assert.Contains("2.2.0", (await ChangeSyncAsync(app, change)).Message);
        await PutSettingsAsync(app, MapsCfg, "com.maps.cfg");
        Assert.Equal(HttpStatusCode.UnprocessableEntity, (await ChangeSettingsAsync(app, MapsPath, Pick("Level", "must"), group: "crew")).Code);
    }

    [Fact]
    public async Task The_players_need_a_signed_in_owner()
    {
        var (app, _) = await AppWithGroupsAsync();
        Directory.CreateDirectory(app.Paths.Profiles);
        File.WriteAllText(Path.Combine(app.Paths.Profiles, AdminId + ".json"), "{\"info\":{\"id\":\"" + AdminId + "\",\"username\":\"Birdeye\"}}");
        var player = (await app.GetAsync("sync/players")).Json.EnumerateArray().Single();
        Assert.Equal((AdminId, "Birdeye"), (Text(player, "id"), Text(player, "name")));
        app.Cookie = null;
        Assert.Equal(HttpStatusCode.Unauthorized, (await app.GetAsync("sync/players")).Code);
        Assert.Equal(HttpStatusCode.Unauthorized, (await app.PostAsync("client-settings/replace-handwritten")).Code);
    }
}
