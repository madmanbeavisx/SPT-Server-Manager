using System.Net;
using System.Text.Json;
using Manager.Core.Mods;

namespace Manager.Tests;

public sealed partial class ApiTests
{
    private const string SyncYaml = "# Mine\nsyncPaths:\n  - BepInEx/plugins\nexclusions:\n  - \"**/*.log\"\n";

    private async Task<(ManagerApp App, string File)> AppWithNarcoNetAsync(string? yaml = SyncYaml)
    {
        var app = App().WithFika(new InstalledMod(7, "g", "Map", "1", 1, false, [], [], [new InstalledFile("BepInEx/plugins/map/map.dll", "h")]));
        var folder = Path.Combine(app.Paths.UserMods, "NarcoNet-Server");
        Directory.CreateDirectory(folder);
        File.WriteAllText(Path.Combine(folder, "NarcoNet.Server.dll"), "");
        var file = Path.Combine(folder, "config.yaml");
        if (yaml is not null) File.WriteAllText(file, yaml);
        return (await app.SignedInAsync(), file);
    }

    [Fact]
    public async Task NarcoNets_settings_are_shown_changed_and_undone()
    {
        var (app, file) = await AppWithNarcoNetAsync();
        var shown = (await app.GetAsync("sync")).Json;
        Assert.True(shown.GetProperty("installed").GetBoolean());
        var mod = shown.GetProperty("mods").EnumerateArray().Single();
        Assert.Equal(("BepInEx/plugins/map", "everyone"), (Text(mod, "id"), Text(mod, "sending")));

        var changed = await app.PostAsync("sync/change",
            new { version = Text(shown, "version"), action = "sending", mod = Text(mod, "id"), value = "never" });
        Assert.Equal(HttpStatusCode.OK, changed.Code);
        Assert.Equal("never", Text(changed.Json.GetProperty("mods")[0], "sending"));
        Assert.Equal(SyncYaml + "  - \"BepInEx/plugins/map\"\n", File.ReadAllText(file));
        Assert.Equal(["start"], app.Spt.Calls); // It never restarts by itself.

        // Someone else's page still has the old version.
        var late = await app.PostAsync("sync/change", new { version = Text(shown, "version"), action = "add", list = "never", paths = new[] { "a" } });
        Assert.Equal(HttpStatusCode.Conflict, late.Code);

        var undone = await app.PostAsync("sync/undo", new { version = Text(changed.Json, "version") });
        Assert.Equal("everyone", Text(undone.Json.GetProperty("mods")[0], "sending"));
        Assert.Equal(SyncYaml, File.ReadAllText(file));
    }

    [Fact]
    public async Task Paths_for_NarcoNet_are_browsed_added_and_removed()
    {
        var (app, _) = await AppWithNarcoNetAsync();
        var files = (await app.GetAsync("sync/files")).Json.GetProperty("files");
        Assert.Equal("SPT_Runtime/user/mods", Text(files[0], "path"));
        Assert.Equal(HttpStatusCode.UnprocessableEntity, (await app.GetAsync("sync/files?path=SPT_Runtime/user/profiles")).Code);

        var version = Text((await app.GetAsync("sync")).Json, "version");
        var added = await app.PostAsync("sync/change", new { version, action = "add", list = "never", paths = new[] { "**/*.tmp", "**/*.bak" } });
        Assert.Equal(3, added.Json.GetProperty("never").GetArrayLength());
        var removed = await app.PostAsync("sync/change", new { version = Text(added.Json, "version"), action = "remove", list = "never", paths = new[] { "**/*.log" } });
        Assert.Equal(["**/*.tmp", "**/*.bak"], removed.Json.GetProperty("never").EnumerateArray().Select(entry => Text(entry, "path")));

        version = Text(removed.Json, "version");
        foreach (object body in new object[]
                 {
                     new { version }, new { version, action = "sending", value = "x" }, new { version, action = "add", list = "x", paths = new[] { "a" } },
                     new { version, action = "add", list = "never", paths = new string?[] { null } }, new { version, action = "remove", list = "never" },
                 })
            Assert.Equal(HttpStatusCode.BadRequest, (await app.PostAsync("sync/change", body)).Code);
        Assert.Equal(HttpStatusCode.UnprocessableEntity,
            (await app.PostAsync("sync/change", new { version, action = "add", list = "never", paths = new[] { "../x" } })).Code);
    }

    [Fact]
    public async Task Without_NarcoNet_or_its_yaml_file_there_is_nothing_to_change()
    {
        var plain = await App().WithFika().SignedInAsync();
        Assert.False((await plain.GetAsync("sync")).Json.GetProperty("installed").GetBoolean());
        Assert.Equal(HttpStatusCode.Conflict, (await plain.PostAsync("sync/undo", new { version = "" })).Code);
        plain.Cookie = null;
        Assert.Equal(HttpStatusCode.Unauthorized, (await plain.GetAsync("sync")).Code);
        Assert.Equal(HttpStatusCode.Unauthorized, (await plain.GetAsync("sync/files")).Code);
    }

    [Theory]
    [InlineData(null, "when SPT starts")]
    [InlineData("a: [", "not valid YAML")]
    public async Task Settings_that_cannot_be_shown_say_why(string? yaml, string message)
    {
        var (app, _) = await AppWithNarcoNetAsync(yaml);
        var shown = (await app.GetAsync("sync")).Json;
        Assert.Contains(message, Text(shown, "trouble"));
        Assert.Equal(JsonValueKind.Null, shown.GetProperty("mods").ValueKind);
    }
}
