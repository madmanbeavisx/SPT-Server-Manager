using System.Net;
using System.Text.Json;
using Manager.Core.Mods;
using Manager.Core.Server;
using Manager.Core.Watching;
using Manager.Web;
using Manager.Web.News;
using Manager.Web.Restarts;
using Microsoft.Extensions.DependencyInjection;

namespace Manager.Tests;

public sealed partial class ApiTests
{
    private static object Daily(string time = "05:00", string zone = "UTC", int wait = 60, bool withQueue = false, bool enabled = true) =>
        new { enabled, days = new[] { 0, 1, 2, 3, 4, 5, 6 }, time, zone, raidWait = wait, withQueue };

    private static List<ServerEvent> Hear(ManagerApp app)
    {
        var heard = new List<ServerEvent>();
        app.Services.GetRequiredService<NewsHub>().Heard += heard.Add;
        return heard;
    }

    /// <summary>Lets time pass in steps of five seconds.</summary>
    private static async Task PassAsync(ManagerApp app, double minutes)
    {
        var service = app.Services.GetRequiredService<RestartService>();
        for (var left = TimeSpan.FromMinutes(minutes); left > TimeSpan.Zero; left -= TimeSpan.FromSeconds(5))
        {
            app.Time.Advance(TimeSpan.FromSeconds(5));
            await service.TickAsync(default);
        }
    }

    private static Task LookAsync(ManagerApp app) => app.Services.GetRequiredService<GameWatch>().LookAsync(default);

    [Fact]
    public async Task The_schedule_of_restarts_is_kept_and_checked()
    {
        var app = await App().WithFika().SignedInAsync();
        var first = (await app.GetAsync("restarts")).Json;
        Assert.False(first.GetProperty("enabled").GetBoolean());
        Assert.Equal(JsonValueKind.Null, first.GetProperty("next").ValueKind);

        var saved = await app.PostAsync("restarts/save", Daily(zone: "Europe/Berlin"));
        Assert.Equal(HttpStatusCode.OK, saved.Code);
        Assert.Equal("2026-01-01T04:00:00+00:00", Text(saved.Json.GetProperty("next"), "at"));
        Assert.True(File.Exists(Path.Combine(app.Paths.DataDir, "restarts.json")));

        Assert.Equal(HttpStatusCode.BadRequest, (await app.PostAsync("restarts/save", Daily(zone: "Nowhere"))).Code);
        Assert.Equal(HttpStatusCode.BadRequest, (await app.PostAsync("restarts/save", Daily(time: "25:00"))).Code);
        Assert.Equal("Europe/Berlin", Text((await app.GetAsync("restarts")).Json, "zone"));
    }

    [Fact]
    public async Task A_planned_restart_warns_in_the_game_and_restarts_SPT()
    {
        var app = await App().WithFika().SignedInAsync();
        await app.PostAsync("restarts/save", Daily());
        var heard = Hear(app);

        await PassAsync(app, 301);

        Assert.Equal(["The server restarts in 30 minutes.", "The server restarts in 10 minutes.", "The server restarts in 1 minute."], app.Game.Said);
        Assert.Equal(["start", "stop", "start"], app.Spt.Calls);
        Assert.Equal([new RestartComing(30, null), new RestartComing(10, null), new RestartComing(1, null)], heard);
    }

    [Fact]
    public async Task A_raid_that_still_loads_holds_a_restart_up()
    {
        var app = await App().WithFika().SignedInAsync();
        await app.PostAsync("restarts/begin", new { minutes = 1 });
        app.Game.View = new GameView([], [], true);
        await PassAsync(app, 5);
        Assert.Equal(["start"], app.Spt.Calls);
        app.Game.View = new GameView([], [], false);
        await PassAsync(app, 2);
        Assert.Equal(["start", "stop", "start"], app.Spt.Calls);
    }

    [Fact]
    public async Task A_countdown_can_be_begun_once_and_canceled()
    {
        var app = await App().WithFika().SignedInAsync();
        var heard = Hear(app);
        Assert.Equal(HttpStatusCode.BadRequest, (await app.PostAsync("restarts/begin", new { minutes = 0 })).Code);
        var begun = await app.PostAsync("restarts/begin", new { minutes = 5 });
        Assert.True(begun.Json.GetProperty("next").GetProperty("counting").GetBoolean());
        Assert.Equal(HttpStatusCode.Conflict, (await app.PostAsync("restarts/begin", new { minutes = 5 })).Code);
        Assert.Equal(HttpStatusCode.OK, (await app.PostAsync("restarts/cancel")).Code);
        Assert.Equal(HttpStatusCode.Conflict, (await app.PostAsync("restarts/cancel")).Code);
        await PassAsync(app, 10);
        Assert.Equal(["start"], app.Spt.Calls);
        Assert.Equal([new RestartCanceled("the panel")], heard);
        await app.PostAsync("server/stop");
        Assert.Equal(HttpStatusCode.Conflict, (await app.PostAsync("restarts/begin", new { minutes = 5 })).Code);
    }

    [Fact]
    public async Task A_restart_waits_while_the_manager_is_busy()
    {
        var app = await App().WithFika().SignedInAsync();
        await app.PostAsync("restarts/begin", new { minutes = 1 });
        var release = new TaskCompletionSource();
        var busy = app.Services.GetRequiredService<OperationGate>().Begin(Operation.Change(), () => { }, _ => release.Task);
        await PassAsync(app, 3);
        Assert.Equal(["start"], app.Spt.Calls);
        release.SetResult();
        await busy;
        await PassAsync(app, 0.1);
        Assert.Equal(["start", "stop", "start"], app.Spt.Calls);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task The_queue_can_be_made_with_a_planned_restart(bool works)
    {
        var app = App().WithFika();
        app.Forge.Mod(4, "Library", "1.2.0", "compatible", "user/mods/m4/a.dll");
        await app.SignedInAsync();
        await EnqueueAsync(app, await PlanIdAsync(app, "install", 4));
        await app.PostAsync("restarts/save", Daily(withQueue: true));
        app.Forge.Down = !works;

        var passing = PassAsync(app, 301);
        while (!passing.IsCompleted) // It waits for the change with the same clock.
        {
            await Task.Delay(10);
            if (app.Spt.Calls.Length > 1) app.Time.Advance(TimeSpan.FromSeconds(5));
        }
        await passing;

        await app.IdleAsync();
        Assert.Equal(["start", "start"], app.Spt.Calls.Where(call => call == "start")); // Once at first, and only once more.
        Assert.Equal(works, app.Store.Load().Any(mod => !mod.BuiltIn));
        Assert.Equal(!works, Text(await app.StatusAsync(), "lastError")?.Contains("queued changes") == true);
    }

    [Fact]
    public async Task What_happens_is_told_with_who_did_it()
    {
        var app = await App().WithFika().SignedInAsync();
        var heard = Hear(app);
        await LookAsync(app);
        await app.PostAsync("server/stop");
        await LookAsync(app);
        app.Time.Advance(TimeSpan.FromSeconds(11));
        await LookAsync(app);
        await app.PostAsync("server/start");
        await LookAsync(app);
        Assert.Equal([new ServerStopped("the panel"), new ServerUp()], heard);

        app.Time.Advance(TimeSpan.FromMinutes(1));
        app.Game.View = new GameView([], [new GameRaid("r", "Alex", null, "Woods", 1)], true);
        await LookAsync(app);
        app.Store.Save([.. app.Store.Load(), new InstalledMod(7, "g", "New", "1.0", 1, false, [], [], [])]);
        app.Time.Advance(TimeSpan.FromSeconds(10));
        await LookAsync(app);
        Assert.Equal("Woods", Assert.IsType<RaidStarted>(heard[2]).Raid.Map);
        Assert.Equal("New", Assert.IsType<ModsChanged>(heard[3]).Mods.Single().Name);
        app.Spt.State = ServerState.Failed;
        await LookAsync(app);
        Assert.Equal(new ServerCrashed(), heard[4]);
    }
}
