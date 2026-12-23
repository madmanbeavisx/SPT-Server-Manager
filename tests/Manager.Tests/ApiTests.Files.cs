using System.Net;
using System.Text;

namespace Manager.Tests;

public sealed partial class ApiTests
{
    private const string ModConfig = "server/my-mod/config.json";

    private async Task<(ManagerApp App, string File)> AppWithModAsync()
    {
        var app = App().WithFika();
        var file = Path.Combine(app.Paths.UserMods, "my-mod", "config.json");
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        File.WriteAllText(file, "{\"a\":1}");
        return (await app.SignedInAsync(), file);
    }

    private static string FileUrl(string path) => "files/text?path=" + Uri.EscapeDataString(path);

    [Fact]
    public async Task Files_are_listed_opened_saved_and_undone()
    {
        var (app, file) = await AppWithModAsync();
        var group = Assert.Single((await app.GetAsync("files")).Json.GetProperty("groups").EnumerateArray().ToArray());
        Assert.Equal(("server", "my-mod"), (Text(group, "area"), Text(group, "name")));
        Assert.Equal(ModConfig, Text(group.GetProperty("files")[0], "path"));

        var opened = (await app.GetAsync(FileUrl(ModConfig))).Json;
        Assert.Equal("{\"a\":1}", Text(opened, "text"));
        var saved = await app.PostAsync("files/save", new { path = ModConfig, text = "{\"a\":2}", version = Text(opened, "version") });
        Assert.Equal(HttpStatusCode.OK, saved.Code);
        Assert.Equal("{\"a\":2}", File.ReadAllText(file));
        Assert.Equal(["start"], app.Spt.Calls); // It never restarts by itself.

        var undone = await app.PostAsync("files/undo", new { path = ModConfig, version = Text(saved.Json, "version") });
        Assert.Equal("{\"a\":1}", Text(undone.Json, "text"));
        Assert.Equal("{\"a\":1}", File.ReadAllText(file));
    }

    [Fact]
    public async Task File_errors_are_plain()
    {
        var (app, file) = await AppWithModAsync();
        var version = Text((await app.GetAsync(FileUrl(ModConfig))).Json, "version");

        var mistake = await app.PostAsync("files/save", new { path = ModConfig, text = "{", version });
        Assert.Equal(HttpStatusCode.UnprocessableEntity, mistake.Code);
        Assert.Contains("not valid JSON", mistake.Message);
        Assert.Equal(HttpStatusCode.Conflict, (await app.PostAsync("files/save", new { path = ModConfig, text = "{}", version = "old" })).Code);
        Assert.Equal(HttpStatusCode.BadRequest, (await app.PostAsync("files/save", new { path = ModConfig, version })).Code);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, (await app.GetAsync(FileUrl("server/../mods.json"))).Code);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, (await app.GetAsync("files/text")).Code);
        Assert.Equal("{\"a\":1}", File.ReadAllText(file));
    }

    [Fact]
    public async Task Files_need_sign_in()
    {
        var (app, file) = await AppWithModAsync();
        app.Cookie = null;
        Assert.Equal(HttpStatusCode.Unauthorized, (await app.GetAsync("files")).Code);
        Assert.Equal(HttpStatusCode.Unauthorized, (await app.GetAsync(FileUrl(ModConfig))).Code);
        Assert.Equal(HttpStatusCode.Unauthorized, (await app.PostAsync("files/save", new { path = ModConfig, text = "{}", version = "" })).Code);
        Assert.Equal("{\"a\":1}", File.ReadAllText(file));
    }

    [Fact]
    public async Task Files_are_not_saved_while_SPT_stops()
    {
        var (app, _) = await AppWithModAsync();
        var version = Text((await app.GetAsync(FileUrl(ModConfig))).Json, "version");
        var held = app.Spt.HoldStop();
        var stop = app.PostAsync("server/stop");
        await app.StatusWhenAsync(s => Text(s, "state") == "stopping");

        Assert.Equal(HttpStatusCode.Conflict, (await app.PostAsync("files/save", new { path = ModConfig, text = "{}", version })).Code);
        held.SetResult();
        await stop;
        Assert.Equal(HttpStatusCode.OK, (await app.PostAsync("files/save", new { path = ModConfig, text = "{}", version })).Code);
    }

    [Fact]
    public async Task A_large_file_can_be_saved_but_not_a_huge_one()
    {
        var (app, file) = await AppWithModAsync();
        var version = Text((await app.GetAsync(FileUrl(ModConfig))).Json, "version");
        var text = "\"" + new string('x', 900_000) + "\"";
        Assert.Equal(HttpStatusCode.OK, (await app.PostAsync("files/save", new { path = ModConfig, text, version })).Code);
        Assert.Equal(text, File.ReadAllText(file));

        var huge = new HttpRequestMessage(HttpMethod.Post, "/api/files/save")
        {
            Content = new StringContent(new string('x', 5_000_000), Encoding.UTF8, "application/json"),
        };
        huge.Headers.Add("X-Manager", "1");
        Assert.Equal(HttpStatusCode.RequestEntityTooLarge, (await app.SendAsync(huge)).Code);
    }
}
