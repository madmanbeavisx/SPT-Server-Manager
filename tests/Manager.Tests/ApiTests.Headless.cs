using System.Net;
using System.Text.Json;
using Manager.Core.ClientSettings;
using Manager.Core.Headless;
using Manager.Core.Mods;
using Manager.Core.Server;
using Manager.Web;

namespace Manager.Tests;

public sealed partial class ApiTests
{
    private ManagerApp HeadlessApp()
    {
        var app = new ManagerApp(_temp) { Headless = new FakePlace() };
        _apps.Add(app);
        app.GitHub.Release("project-fika/Fika-Headless", "v2.0.0", ("Fika.Headless.2.0.0.zip", Archive(("BepInEx/plugins/Fika/Fika.Headless.dll", "headless"))));
        return app.WithFika();
    }

    private static object Settings(string name = "Raid host 1", int port = 25566, Guid? id = null, string place = "windows", bool withSpt = true) =>
        new { id, name, place, port, address = "10.0.0.5", startWithSpt = withSpt, updateRate = 60, botSleeping = false, cleanMinutes = 15 };

    private static async Task<JsonElement> HeadlessAsync(ManagerApp app)
    {
        var answer = await app.GetAsync("headless");
        Assert.True(answer.Code == HttpStatusCode.OK, answer.Json.ToString());
        return answer.Json;
    }

    private static async Task<JsonElement> HeadlessWhenAsync(ManagerApp app, Func<JsonElement, bool> condition)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        while (true)
        {
            var view = await HeadlessAsync(app);
            if (condition(view)) return view;
            Assert.False(limit.IsCancellationRequested, "The view stayed at " + view);
            await Task.Delay(10);
            app.Time.Advance(TimeSpan.FromSeconds(1));
        }
    }

    private static string StateOf(JsonElement view, int at = 0) => Text(Items(view, "clients")[at], "state")!;

    private async Task CopyAsync(ManagerApp app)
    {
        var game = SmallGame.Make(Path.Combine(_temp, "game"));
        var answer = await app.PostAsync("headless/game", new { gameFolder = game, folder = Path.Combine(_temp, "headless") });
        Assert.True(answer.Code == HttpStatusCode.OK, answer.Json.ToString());
        var view = await HeadlessWhenAsync(app, view => !view.GetProperty("copy").GetProperty("copying").GetBoolean());
        Assert.Null(Text(view.GetProperty("copy"), "error"));
        Assert.Equal("5.0.0", Text(view.GetProperty("copy"), "version"));
    }

    private static async Task<Guid> CreateAsync(ManagerApp app, string name = "Raid host 1", int port = 25566, bool withSpt = true)
    {
        var answer = await app.PostAsync("headless/create", Settings(name, port, withSpt: withSpt));
        Assert.True(answer.Code == HttpStatusCode.OK, answer.Json.ToString());
        return Items(answer.Json, "clients").Single(client => Text(client, "name") == name).GetProperty("id").GetGuid();
    }

    [WindowsFact]
    public async Task Creates_changes_and_removes_a_headless_client()
    {
        var app = await HeadlessApp().SignedInAsync();
        await CopyAsync(app);

        var id = await CreateAsync(app, "<img src=x>");
        await HeadlessWhenAsync(app, _ => app.Headless!.IsRunning(id)); // It was launched too.
        Assert.Equal("<img src=x>", app.HeadlessFika.Names["profile-1"]);
        var folder = Path.Combine(_temp, "headless", "clients", id.ToString("N"));
        Assert.True(File.Exists(Path.Combine(folder, "BepInEx/plugins/Fika/Fika.Headless.dll")));
        Assert.Contains("25566", File.ReadAllText(Path.Combine(folder, "BepInEx/config/com.fika.core.cfg")));

        app.HeadlessFika.Connected = new Dictionary<string, int> { ["profile-1"] = 0 };
        await HeadlessWhenAsync(app, view => StateOf(view) == "ready");
        var changed = await app.PostAsync("headless/change", Settings("Second name", 25570, id));
        Assert.Equal((HttpStatusCode.OK, "Second name"), (changed.Code, Text(Items(changed.Json, "clients")[0], "name")));
        Assert.Equal("Second name", app.HeadlessFika.Names["profile-1"]);
        await HeadlessWhenAsync(app, _ => app.Headless!.StartedOf(id).Count == 2); // Nobody played, so it starts again with the new port.
        Assert.Contains("25570", File.ReadAllText(Path.Combine(folder, "BepInEx/config/com.fika.core.cfg")));

        var removed = await app.PostAsync("headless/remove", new { id });
        Assert.Equal(HttpStatusCode.OK, removed.Code);
        Assert.Empty(Items(removed.Json, "clients"));
        Assert.False(app.Headless!.IsRunning(id));
        Assert.False(Directory.Exists(folder));
        Assert.Empty(app.HeadlessFika.Names);
        Assert.True(File.Exists(Path.Combine(_temp, "headless/shared/EscapeFromTarkov_Data/level1"))); // The shared copy stays.
    }

    [WindowsFact]
    public async Task A_headless_client_can_be_stopped_and_started()
    {
        var app = await HeadlessApp().SignedInAsync();
        await CopyAsync(app);
        var id = await CreateAsync(app);
        await HeadlessWhenAsync(app, _ => app.Headless!.IsRunning(id));

        Assert.Equal("stopped", StateOf((await app.PostAsync("headless/stop", new { id })).Json));
        Assert.False(app.Headless!.IsRunning(id));
        Assert.Equal("starting", StateOf((await app.PostAsync("headless/start", new { id })).Json));
        await HeadlessWhenAsync(app, _ => app.Headless!.IsRunning(id));
        Assert.Equal(["one", "the last line"], (await app.GetAsync("headless/log?id=" + id)).Json.GetProperty("lines").EnumerateArray().Select(line => line.GetString()));

        await app.PostAsync("server/stop");
        Assert.False(app.Headless!.IsRunning(id));
        var refused = await app.PostAsync("headless/start", new { id });
        Assert.Equal((HttpStatusCode.Conflict, "Start SPT first."), (refused.Code, refused.Message));
        await app.PostAsync("server/start");
        await HeadlessWhenAsync(app, _ => app.Headless!.IsRunning(id));
        await app.StopHostAsync();
        Assert.False(app.Headless!.IsRunning(id)); // Closing the manager stops the clients.
    }

    [WindowsFact]
    public async Task A_raid_is_named_before_it_ends()
    {
        var app = await HeadlessApp().SignedInAsync();
        app.Forge.WithFika().Mod(7, "Server thing", "1.0.0", "compatible", "user/mods/thing/thing.dll");
        await CopyAsync(app);
        var id = await CreateAsync(app);
        await HeadlessWhenAsync(app, _ => app.Headless!.IsRunning(id));
        Assert.Null(Text(await app.StatusAsync(), "raid"));

        app.HeadlessFika.Connected = new Dictionary<string, int> { ["profile-1"] = 4 };
        var view = await HeadlessWhenAsync(app, view => StateOf(view) == "inRaid");
        const string warning = "A raid with 3 players is running on Raid host 1. It ends.";
        Assert.Equal(warning, Text(Items(view, "clients")[0], "raid"));
        Assert.Equal(warning, Text(await app.StatusAsync(), "raid"));
        var plan = await app.PostAsync("plan", new { kind = "install", modIds = new[] { 7 } });
        Assert.Contains(warning, Items(plan.Json, "warnings").Select(text => text.GetString()));
    }

    [WindowsFact]
    public async Task No_start_with_another_version_of_SPT()
    {
        var app = await HeadlessApp().SignedInAsync();
        await CopyAsync(app);
        var id = await CreateAsync(app, withSpt: false);
        await HeadlessWhenAsync(app, _ => app.Headless!.IsRunning(id));
        await app.DisposeAsync();

        var newer = new ManagerApp(_temp) { Headless = new FakePlace(), SptVersion = "5.0.1" };
        _apps.Add(newer);
        await newer.WithFika().SignedInAsync();
        await newer.PostAsync("headless/start", new { id });
        var view = await HeadlessWhenAsync(newer, view => StateOf(view) == "givenUp");
        Assert.Contains("Copy the game again", Text(Items(view, "clients")[0], "reason"));
        Assert.False(view.GetProperty("copy").GetProperty("current").GetBoolean());
        Assert.Empty(newer.Headless!.StartedOf(id));
    }

    [WindowsFact]
    public async Task Wrong_values_are_refused_with_a_reason()
    {
        var app = await HeadlessApp().SignedInAsync();
        var early = await app.PostAsync("headless/create", Settings());
        Assert.Equal(HttpStatusCode.UnprocessableEntity, early.Code);
        Assert.Contains("Copy the game first", early.Message);
        foreach (var (gameFolder, folder) in new[] { ("", ""), ("relative", "other"), (@"\\server\share", _temp), (_temp, Path.Combine(_temp, "headless")) })
            Assert.Equal(HttpStatusCode.UnprocessableEntity, (await app.PostAsync("headless/game", new { gameFolder, folder })).Code);
        await CopyAsync(app);

        foreach (var wrong in new[] { Settings(name: ""), Settings(port: 80), Settings(place: "moon"), Settings(place: "docker"), new { name = "x" } })
        {
            var answer = await app.PostAsync("headless/create", wrong);
            Assert.True(answer.Code is HttpStatusCode.UnprocessableEntity or HttpStatusCode.BadRequest, answer.Json.ToString());
            Assert.NotEmpty(answer.Message);
        }
        var id = await CreateAsync(app);
        var same = await app.PostAsync("headless/create", Settings("Other"));
        Assert.Contains("25566", same.Message);
        Assert.Equal(HttpStatusCode.NotFound, (await app.PostAsync("headless/start", new { id = Guid.NewGuid() })).Code);
        await HeadlessWhenAsync(app, _ => app.Headless!.IsRunning(id));
        var busy = await app.PostAsync("headless/game", new { gameFolder = Path.Combine(_temp, "game"), folder = Path.Combine(_temp, "headless") });
        Assert.Equal((HttpStatusCode.Conflict, "Stop the headless clients first. They use the copy of the game."), (busy.Code, busy.Message));
        Assert.Single(Items(await HeadlessAsync(app), "clients"));
    }

    [Fact]
    public async Task Headless_clients_need_the_right_kind_of_panel()
    {
        var app = await App().WithFika().SignedInAsync(); // As in the container.
        var view = await HeadlessAsync(app);
        Assert.Contains("without Docker", Text(view, "whyNot"));
        var answer = await app.PostAsync("headless/create", Settings());
        Assert.Equal((HttpStatusCode.Conflict, Text(view, "whyNot")), (answer.Code, answer.Message));
    }

    [WindowsFact]
    public async Task Settings_for_all_headless_clients()
    {
        var app = HeadlessApp();
        app.WithFika(Installed(7, "Map mod", client: "BepInEx/plugins/Map/map.dll"), Installed(8, "Server thing", server: "user/mods/thing/a.dll"));
        ClientFile(app, 7, "BepInEx/plugins/Map/map.dll");
        await app.SignedInAsync();
        await CopyAsync(app);
        var mod = Assert.Single(Items(await HeadlessAsync(app), "mods"));
        Assert.Equal(("Map mod", false), (Text(mod, "name"), mod.GetProperty("skipped").GetBoolean()));

        Assert.Equal(HttpStatusCode.OK, (await app.PostAsync("headless/wide", new { raids = 3, level = false })).Code);
        Assert.Equal(new FikaWide(3, false), app.HeadlessFika.Wide);
        Assert.Equal(HttpStatusCode.OK, (await app.PostAsync("headless/skip", new { ids = new[] { 7 } })).Code);
        Assert.True(Assert.Single(Items(await HeadlessAsync(app), "mods")).GetProperty("skipped").GetBoolean());

        var id = await CreateAsync(app);
        await HeadlessWhenAsync(app, _ => app.Headless!.IsRunning(id));
        var map = Path.Combine(_temp, "headless", "clients", id.ToString("N"), "BepInEx/plugins/Map/map.dll");
        Assert.False(File.Exists(map));
        app.HeadlessFika.Connected = new Dictionary<string, int> { ["profile-1"] = 0 };
        await app.PostAsync("headless/skip", new { ids = Array.Empty<int>() });
        await HeadlessWhenAsync(app, _ => app.Headless!.StartedOf(id).Count == 2);
        Assert.True(File.Exists(map));
    }
}

public sealed partial class ApiTests
{
    [Fact]
    public async Task Headless_routes_need_a_sign_in_and_the_header()
    {
        var app = App().WithFika();
        string[] changes = ["game", "create", "change", "start", "stop", "remove", "wide", "skip"];
        foreach (var path in new[] { "", "/log?id=" + Guid.NewGuid() }) Assert.Equal(HttpStatusCode.Unauthorized, (await app.GetAsync("headless" + path)).Code);
        foreach (var path in changes) Assert.Equal(HttpStatusCode.Unauthorized, (await app.PostAsync("headless/" + path)).Code);

        await app.SignedInAsync();
        foreach (var path in changes)
        {
            var request = new HttpRequestMessage(HttpMethod.Post, "/api/headless/" + path) { Content = System.Net.Http.Json.JsonContent.Create(new { }) };
            Assert.Equal(HttpStatusCode.BadRequest, (await app.SendAsync(request)).Code);
        }
    }
}
