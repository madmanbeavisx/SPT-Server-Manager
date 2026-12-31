using System.IO.Compression;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Manager.Core.Files;
using Manager.Core.Mods;

namespace Manager.Tests;

public sealed partial class ApiTests
{
    private const string MapsPath = "BepInEx/config/com.maps.cfg";
    private const string MapsCfg =
        "## Settings file was created by plugin Dynamic Maps v1.4.1\n\n[Map]\n\n## Shows bosses.\n# Setting type: Boolean\n# Default value: true\nBosses = true\n\n# Setting type: Int32\n# Acceptable value range: From 0 to 3\nLevel = 1\n";

    private static InstalledMod MapsMod => new(7, "com.maps", "Maps", "1", 1, false, [], [],
        [new InstalledFile("BepInEx/plugins/Maps/presets/a.txt", "h")]);

    private async Task<ManagerApp> SettingsAppAsync()
    {
        var app = App().WithFika(MapsMod);
        var file = Path.Combine(app.Paths.ClientFiles(7), "BepInEx/plugins/Maps/presets/a.txt");
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        File.WriteAllText(file, "a");
        var program = Path.Combine(AppContext.BaseDirectory, "server-settings");
        foreach (var part in new[] { "plugins/ServerSettings/ServerSettings.dll", "patchers/ServerSettings/ServerSettings.Patcher.dll" })
        {
            var target = Path.Combine(program, "BepInEx", part);
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            if (!File.Exists(target)) File.WriteAllText(target, "program");
        }
        return await app.SignedInAsync();
    }

    private static Task<ManagerApp.Answer> SendSettingsAsync(ManagerApp app, byte[] content, string name, string? folder = null, string? id = null)
    {
        var body = new ByteArrayContent(content);
        body.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
        var request = new HttpRequestMessage(HttpMethod.Post, "/api/client-settings/upload?name=" + Uri.EscapeDataString(name)
            + (folder is null ? "" : "&folder=" + Uri.EscapeDataString(folder)) + (id is null ? "" : "&id=" + id)) { Content = body };
        request.Headers.Add("X-Manager", "1");
        return app.SendAsync(request);
    }

    private static Task<ManagerApp.Answer> SendSettingsAsync(ManagerApp app, string text, string name, string? folder = null, string? id = null) =>
        SendSettingsAsync(app, Encoding.UTF8.GetBytes(text), name, folder, id);

    private static async Task<JsonElement> PutSettingsAsync(ManagerApp app, string text, string name, string? folder = null)
    {
        var seen = await SendSettingsAsync(app, text, name, folder);
        Assert.True(seen.Code == HttpStatusCode.OK, seen.Json.ToString());
        Assert.Equal(HttpStatusCode.OK, (await app.PostAsync("client-settings/upload/apply", new { id = Text(seen.Json, "id") })).Code);
        return (await app.GetAsync("client-settings")).Json;
    }

    private static Task<ManagerApp.Answer> OpenSettingsAsync(ManagerApp app, string path) =>
        app.GetAsync("client-settings/file?path=" + Uri.EscapeDataString(path));

    private static async Task<Dictionary<string, string>> PackAsync(ManagerApp app)
    {
        var answer = await app.SendAsync(new HttpRequestMessage(HttpMethod.Get, "/pack/" + Text(await app.StatusAsync(), "packCode")));
        using var zip = new ZipArchive(await answer.Response.Content.ReadAsStreamAsync());
        return zip.Entries.ToDictionary(e => e.FullName, e => new StreamReader(e.Open()).ReadToEnd());
    }

    [Fact]
    public async Task Client_settings_are_uploaded_chosen_saved_and_sent()
    {
        var app = await SettingsAppAsync();

        var seen = (await SendSettingsAsync(app, MapsCfg, "com.maps.cfg")).Json;
        var file = Assert.Single(Items(seen, "files"));
        Assert.Equal((MapsPath, true), (Text(file, "path"), file.GetProperty("isNew").GetBoolean()));
        Assert.Empty(Items((await app.GetAsync("client-settings")).Json, "files")); // Only shown so far.

        Assert.Equal(HttpStatusCode.OK, (await app.PostAsync("client-settings/upload/apply", new { id = Text(seen, "id") })).Code);
        var row = Assert.Single(Items((await app.GetAsync("client-settings")).Json, "files"));
        Assert.Equal((MapsPath, "Maps", true, 0), (Text(row, "path"), Text(row, "mod"), row.GetProperty("installed").GetBoolean(), row.GetProperty("must").GetInt32()));

        var opened = (await OpenSettingsAsync(app, MapsPath)).Json;
        var bosses = Items(opened, "settings").First();
        Assert.Equal(("Map", "Bosses", "true", "Shows bosses.", "Boolean", "own"), (Text(bosses, "section"), Text(bosses, "key"),
            Text(bosses, "value"), Text(bosses, "description"), Text(bosses, "type"), Text(bosses, "choice")));

        var saved = await app.PostAsync("client-settings/save", new
        {
            path = MapsPath, version = Text(opened, "version"), text = Text(opened, "text"), send = false,
            values = new[] { new { section = "Map", key = "Bosses", value = "false" } },
            choices = new[] { new { section = "Map", key = "Bosses", choice = "must" } },
        });
        Assert.True(saved.Code == HttpStatusCode.OK, saved.Json.ToString());
        Assert.Contains("Bosses = false", Text(saved.Json, "text"));
        Assert.True(saved.Json.GetProperty("canUndo").GetBoolean());

        var pack = await PackAsync(app);
        var rules = JsonDocument.Parse(pack["BepInEx/plugins/ServerSettings/rules.json"]).RootElement;
        Assert.Equal(("Bosses", "false"), rules.GetProperty("Settings").EnumerateArray().Select(s => (Text(s, "Key"), Text(s, "Value"))).Single());
        Assert.Contains("BepInEx/patchers/ServerSettings/ServerSettings.Patcher.dll", pack.Keys);
        Assert.Equal(["start"], app.Spt.Calls); // SPT is not restarted.

        var undone = await app.PostAsync("client-settings/undo", new { path = MapsPath, version = Text(saved.Json, "version") });
        Assert.Equal("own", Text(Items(undone.Json, "settings").First(), "choice"));
        Assert.DoesNotContain("BepInEx/plugins/ServerSettings/rules.json", (await PackAsync(app)).Keys);
    }

    [Fact]
    public async Task Two_open_tabs_cannot_overwrite_each_other()
    {
        var app = await SettingsAppAsync();
        await PutSettingsAsync(app, MapsCfg, "com.maps.cfg");
        var version = Text((await OpenSettingsAsync(app, MapsPath)).Json, "version");
        object Change(string text) => new { path = MapsPath, version, text, choices = Array.Empty<object>(), send = false };

        Assert.Equal(HttpStatusCode.OK, (await app.PostAsync("client-settings/save", Change(MapsCfg.Replace("Level = 1", "Level = 2")))).Code);
        Assert.Equal(HttpStatusCode.Conflict, (await app.PostAsync("client-settings/save", Change(MapsCfg))).Code);
        Assert.Contains("Level = 2", Text((await OpenSettingsAsync(app, MapsPath)).Json, "text"));
    }

    [Fact]
    public async Task A_newer_upload_says_what_changes()
    {
        var app = await SettingsAppAsync();
        await PutSettingsAsync(app, MapsCfg, "com.maps.cfg");
        var file = Items((await SendSettingsAsync(app, MapsCfg.Replace("Level = 1", "Floor = 1"), "com.maps.cfg")).Json, "files").Single();
        Assert.False(file.GetProperty("isNew").GetBoolean());
        Assert.Equal(["Map: Floor"], Items(file, "added").Select(s => s.GetString()));
        Assert.Equal(["Map: Level"], Items(file, "gone").Select(s => s.GetString()));
    }

    [Fact]
    public async Task Loose_files_go_where_the_mod_has_them()
    {
        var app = await SettingsAppAsync();
        Assert.Equal(HttpStatusCode.BadRequest, (await SendSettingsAsync(app, "{}", "hard.json")).Code);
        Assert.Equal(HttpStatusCode.BadRequest, (await SendSettingsAsync(app, "{}", "hard.json", "BepInEx/plugins/Other")).Code);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, (await SendSettingsAsync(app, "{}", "../hard.json", "BepInEx/config")).Code);
        Assert.Equal(["BepInEx/config", "BepInEx/plugins/Maps", "BepInEx/plugins/Maps/presets"],
            Items((await app.GetAsync("client-settings")).Json, "folders").Select(f => f.GetString()));

        // Several files are looked at together.
        var first = (await SendSettingsAsync(app, "{}", "hard.json", "BepInEx/plugins/Maps/presets")).Json;
        var both = (await SendSettingsAsync(app, MapsCfg, "com.maps.cfg", id: Text(first, "id"))).Json;
        Assert.Equal(["BepInEx/plugins/Maps/presets/hard.json", MapsPath], Items(both, "files").Select(f => Text(f, "path")));
        Assert.Equal(HttpStatusCode.Conflict, (await app.PostAsync("client-settings/upload/apply", new { id = Text(first, "id") })).Code);
        Assert.Equal(HttpStatusCode.OK, (await app.PostAsync("client-settings/upload/apply", new { id = Text(both, "id") })).Code);
        Assert.Equal(2, Items((await app.GetAsync("client-settings")).Json, "files").Count());
        Assert.Equal(HttpStatusCode.Conflict, (await app.PostAsync("client-settings/upload/apply", new { id = Text(both, "id") })).Code);
    }

    [Fact]
    public async Task Settings_come_out_of_an_archive()
    {
        var app = await SettingsAppAsync();
        var seen = await SendSettingsAsync(app, Archive(("BepInEx/config/com.maps.cfg", MapsCfg), ("BepInEx/config/Maps/x.json", "{}"), ("notes.txt", "")), "all.zip");
        Assert.Equal([MapsPath, "BepInEx/config/Maps/x.json"], Items(seen.Json, "files").Select(f => Text(f, "path")));
    }

    [Fact]
    public async Task Archives_that_are_not_only_settings_are_refused()
    {
        var app = await SettingsAppAsync();
        foreach (var archive in new[]
        {
            Archive(("BepInEx/config/a.cfg", "a = 1"), ("BepInEx/plugins/a.dll", "x")),
            Archive(("BepInEx/config/a.cfg", "a = 1"), ("user/mods/a/config.json", "{}")),
            Archive(("notes.txt", "x")),
            Archive(Enumerable.Range(0, 201).Select(i => ($"BepInEx/config/{i}.cfg", "a = 1")).ToArray()),
            Archive(("BepInEx/config/large.txt", new string('x', FileEditor.MaxBytes + 1))),
            Archive(("BepInEx/config/BepInEx.cfg", "a = 1")),
        })
            Assert.Equal(HttpStatusCode.UnprocessableEntity, (await SendSettingsAsync(app, archive, "a.zip")).Code);

        Assert.Empty(Items((await app.GetAsync("client-settings")).Json, "files"));
        Assert.Empty(Uploads(app));
        Assert.False(Directory.Exists(Path.Combine(app.Paths.ClientSettings, "incoming")));
    }

    [Fact]
    public async Task Fikas_file_has_a_warning()
    {
        var app = await SettingsAppAsync();
        var file = Items((await SendSettingsAsync(app, "[Network]\nForce IP = \n", "com.fika.core.cfg")).Json, "files").Single();
        Assert.Contains("Force IP", Text(file, "warning"));
    }

    [Fact]
    public async Task Preview_saves_nothing()
    {
        var app = await SettingsAppAsync();
        await PutSettingsAsync(app, MapsCfg, "com.maps.cfg");
        var answer = (await app.PostAsync("client-settings/preview", new
        {
            path = MapsPath, text = MapsCfg,
            values = new[] { new { section = "Map", key = "Level", value = "9" }, new { section = "Map", key = "Bosses", value = "false" } },
        })).Json;

        Assert.Equal(["Level"], Items(answer, "mistakes").Select(m => Text(m, "key")));
        Assert.Equal("false", Text(Items(answer, "settings").First(), "value"));
        Assert.Contains("Bosses = false", Text(answer, "text"));
        Assert.Equal(MapsCfg, Text((await OpenSettingsAsync(app, MapsPath)).Json, "text"));
    }

    [Fact]
    public async Task A_starting_value_is_given_again_and_files_are_removed()
    {
        var app = await SettingsAppAsync();
        await PutSettingsAsync(app, MapsCfg, "com.maps.cfg");
        var opened = (await OpenSettingsAsync(app, MapsPath)).Json;
        var saved = (await app.PostAsync("client-settings/save", new
        {
            path = MapsPath, version = Text(opened, "version"), text = MapsCfg, send = false,
            choices = new[] { new { section = "Map", key = "Level", choice = "start" } },
        })).Json;
        var again = await app.PostAsync("client-settings/again", new { path = MapsPath, version = Text(saved, "version"), section = "Map", key = "Level" });
        Assert.Equal(2, Items(again.Json, "settings").Last().GetProperty("round").GetInt32());

        var download = await app.SendAsync(new HttpRequestMessage(HttpMethod.Get, "/api/client-settings/download?path=" + MapsPath));
        Assert.Equal(MapsCfg, await download.Response.Content.ReadAsStringAsync());
        Assert.Equal("com.maps.cfg", download.Response.Content.Headers.ContentDisposition?.FileName);

        Assert.Equal(HttpStatusCode.OK, (await app.PostAsync("client-settings/remove", new { path = MapsPath, version = Text(again.Json, "version") })).Code);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, (await OpenSettingsAsync(app, MapsPath)).Code);
        Assert.Contains("ServerSettings.dll", (await PackAsync(app))["REMOVE-THESE-FILES.txt"]);
    }

    [Fact]
    public async Task Wrong_requests_are_refused()
    {
        var app = await SettingsAppAsync();
        await PutSettingsAsync(app, MapsCfg, "com.maps.cfg");
        var version = Text((await OpenSettingsAsync(app, MapsPath)).Json, "version");
        Assert.Equal(HttpStatusCode.BadRequest, (await app.PostAsync("client-settings/save", new { path = MapsPath, version })).Code);
        Assert.Equal(HttpStatusCode.BadRequest, (await app.PostAsync("client-settings/save",
            new { path = MapsPath, version, text = MapsCfg, choices = new[] { new { section = "Map", key = "Level", choice = "other" } } })).Code);
        Assert.Equal(HttpStatusCode.BadRequest, (await app.PostAsync("client-settings/preview", new { path = MapsPath })).Code);
        Assert.Equal(HttpStatusCode.Conflict, (await app.PostAsync("client-settings/upload/apply", new { })).Code);
        var value = await app.PostAsync("client-settings/save", new { path = MapsPath, version, text = MapsCfg.Replace("Level = 1", "Level = 9") });
        Assert.Equal(HttpStatusCode.UnprocessableEntity, value.Code);
        Assert.Contains("0 to 3", value.Message);
    }

    [Fact]
    public async Task Client_settings_need_sign_in()
    {
        var app = await SettingsAppAsync();
        app.Cookie = null;
        foreach (var path in new[] { "", "/file?path=x", "/download?path=x" })
            Assert.Equal(HttpStatusCode.Unauthorized, (await app.GetAsync("client-settings" + path)).Code);
        foreach (var path in new[] { "preview", "upload/apply", "save", "again", "undo", "remove" })
            Assert.Equal(HttpStatusCode.Unauthorized, (await app.PostAsync("client-settings/" + path)).Code);
        Assert.Equal(HttpStatusCode.Unauthorized, (await SendSettingsAsync(app, MapsCfg, "com.maps.cfg")).Code);
    }

    [Fact]
    public async Task The_page_is_warned_when_NarcoNet_holds_the_plugin_back()
    {
        var (app, file) = await AppWithNarcoNetAsync("syncPaths:\n  - BepInEx/plugins\n  - BepInEx/patchers\nexclusions: []\n");
        Assert.Equal(JsonValueKind.Null, (await app.GetAsync("client-settings")).Json.GetProperty("warning").ValueKind);
        Assert.True((await app.GetAsync("client-settings")).Json.GetProperty("narcoNet").GetBoolean());

        File.WriteAllText(file, "syncPaths:\n  - BepInEx/plugins\n");
        Assert.Contains("BepInEx/patchers/ServerSettings", Text((await app.GetAsync("client-settings")).Json, "warning"));
        File.WriteAllText(file, "syncPaths:\n  - BepInEx/plugins\n  - BepInEx/patchers\nexclusions:\n  - \"**/*.json\"\n");
        Assert.Contains("rules.json", Text((await app.GetAsync("client-settings")).Json, "warning"));
    }

    [Fact]
    public async Task The_page_names_a_sent_file_that_NarcoNet_holds_back()
    {
        var (app, _) = await AppWithNarcoNetAsync("syncPaths:\n  - BepInEx/plugins\n  - BepInEx/patchers\nexclusions:\n  - BepInEx/plugins/map/bots.json\n");
        await PutSettingsAsync(app, "{}", "bots.json", "BepInEx/plugins/map");
        Assert.Equal(JsonValueKind.Null, (await app.GetAsync("client-settings")).Json.GetProperty("warning").ValueKind); // Not sent yet.

        var file = (await OpenSettingsAsync(app, "BepInEx/plugins/map/bots.json")).Json;
        await app.PostAsync("client-settings/save", new { path = Text(file, "path"), version = Text(file, "version"), text = "{}", send = true });
        Assert.Contains("BepInEx/plugins/map/bots.json", Text((await app.GetAsync("client-settings")).Json, "warning"));
    }

    [Fact]
    public async Task Client_settings_are_not_saved_while_SPT_stops()
    {
        var app = await SettingsAppAsync();
        await PutSettingsAsync(app, MapsCfg, "com.maps.cfg");
        var version = Text((await OpenSettingsAsync(app, MapsPath)).Json, "version");
        var held = app.Spt.HoldStop();
        var stop = app.PostAsync("server/stop");
        await app.StatusWhenAsync(s => Text(s, "state") == "stopping");
        Assert.Equal(HttpStatusCode.Conflict, (await app.PostAsync("client-settings/remove", new { path = MapsPath, version })).Code);
        held.SetResult();
        await stop;
        Assert.Equal(HttpStatusCode.OK, (await OpenSettingsAsync(app, MapsPath)).Code);
    }
}
