using System.Net;
using System.Text.Json;
using Discord;
using Manager.Core.Headless;
using Manager.Core.Server;
using Manager.Web.Chat;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Manager.Tests;

public sealed partial class ApiTests
{
    private static Task PingAsync(ManagerApp app) => app.Services.GetRequiredService<PingService>().TickAsync(default);

    private static string WaitFile(ManagerApp app) => Path.Combine(app.Paths.DataDir, "discord-waits.json");

    private static string Player(ManagerApp app, int number, string name, int level, string? user = null)
    {
        var id = $"69000000000000000000000{number}";
        Directory.CreateDirectory(app.Paths.Profiles);
        File.WriteAllText(Path.Combine(app.Paths.Profiles, id + ".json"), PlayerRecordsTests.Profile(name, level, 4, 1, 8, user));
        return id;
    }

    // ---- /notify ----

    [Fact]
    public async Task Whoever_waits_for_the_server_is_pinged_once()
    {
        var app = await BotAppAsync();
        Assert.Equal("The server is up already", (await app.Chat.AskAsync("notify", "server")).Message.Title);
        app.Spt.State = ServerState.Stopped;
        foreach (var user in new ulong[] { 1, 2, 1 }) Assert.Equal("You will be pinged here", (await app.Chat.AskAsync("notify", "server", user: user)).Message.Title);
        await PingAsync(app);
        app.Spt.State = ServerState.Starting;
        await PingAsync(app);
        Assert.Empty(app.Chat.Pings);

        app.Spt.State = ServerState.Running;
        await PingAsync(app);
        await PingAsync(app);
        var ping = Assert.Single(app.Chat.Pings);
        Assert.Equal((FakeChat.News, "🟢 The server is up"), (ping.Channel, ping.Message.Title));
        Assert.Equal([1ul, 2ul], ping.Users.Order());
    }

    [Fact]
    public async Task A_wait_can_be_ended()
    {
        var app = await BotAppAsync();
        app.Spt.State = ServerState.Stopped;
        Assert.Equal("You were not waiting for anything", (await app.Chat.AskAsync("notify", "nothing")).Message.Title);
        await app.Chat.AskAsync("notify", "server");
        await app.Chat.AskAsync("notify", "server", user: 2);
        Assert.Equal("You will not be pinged", (await app.Chat.AskAsync("notify", "nothing")).Message.Title);
        app.Spt.State = ServerState.Running;
        await PingAsync(app);
        Assert.Equal([2ul], Assert.Single(app.Chat.Pings).Users);
        Assert.Contains("Choose what to wait for", (await app.Chat.AskAsync("notify", "x")).Message.Text);
    }

    [Fact]
    public async Task A_wait_survives_a_restart_of_the_panel_but_not_a_week()
    {
        var app = await BotAppAsync();
        app.Spt.State = ServerState.Stopped;
        await app.Chat.AskAsync("notify", "server");
        var again = new WaitList(app.Paths, app.Services.GetRequiredService<ILogger<WaitList>>());
        Assert.Equal((1ul, FakeChat.News, WaitKind.Server), again.All.Select(wait => (wait.User, wait.Channel, wait.For)).Single());

        app.Time.Advance(TimeSpan.FromDays(7));
        app.Spt.State = ServerState.Running;
        await PingAsync(app);
        Assert.Empty(app.Chat.Pings);
        Assert.Empty(app.Services.GetRequiredService<WaitList>().All);
    }

    [Fact]
    public async Task A_broken_list_of_waits_does_not_stop_the_panel()
    {
        var app = App().WithFika();
        Directory.CreateDirectory(app.Paths.DataDir);
        File.WriteAllText(WaitFile(app), "{ broken");
        await BotAppAsync(app: app);
        app.Spt.State = ServerState.Stopped;
        Assert.Equal("You will be pinged here", (await app.Chat.AskAsync("notify", "server")).Message.Title);
    }

    [Fact]
    public async Task A_ping_is_only_promised_where_the_bot_can_write()
    {
        var app = await BotAppAsync();
        app.Spt.State = ServerState.Stopped;
        Assert.Contains("cannot write in this channel", (await app.Chat.AskAsync("notify", "server", channel: 5)).Message.Text); // Such as a thread.
        app.Chat.Channels[1] = app.Chat.Channels[1] with { Lacks = [ChatRight.Send] };
        Assert.Contains("cannot write in this channel", (await app.Chat.AskAsync("notify", "server")).Message.Text);
        app.Chat.Channels[1] = app.Chat.Channels[1] with { Lacks = [ChatRight.Pin] };
        Assert.Equal("You will be pinged here", (await app.Chat.AskAsync("notify", "server")).Message.Title);
    }

    [Fact]
    public async Task Pings_wait_for_Discord_but_not_for_a_channel_that_is_gone()
    {
        var app = await BotAppAsync();
        app.Spt.State = ServerState.Stopped;
        await app.Chat.AskAsync("notify", "server");
        app.Spt.State = ServerState.Running;
        app.Chat.State = ChatState.Connecting;
        await PingAsync(app);
        app.Chat.State = ChatState.Connected;
        app.Chat.Trouble = new ChatException(ChatTrouble.Other, "Discord could not be reached.");
        await PingAsync(app);
        app.Chat.Trouble = null;
        await PingAsync(app);
        Assert.Empty(app.Chat.Pings); // It is tried again after a minute.
        app.Time.Advance(TimeSpan.FromMinutes(1));
        await PingAsync(app);
        Assert.Single(app.Chat.Pings);

        app.Spt.State = ServerState.Stopped;
        await app.Chat.AskAsync("notify", "server");
        app.Spt.State = ServerState.Running;
        app.Chat.Trouble = new ChatException(ChatTrouble.NotAllowed, "The bot is not allowed to.");
        await PingAsync(app);
        app.Chat.Trouble = null;
        app.Time.Advance(TimeSpan.FromMinutes(5));
        await PingAsync(app);
        Assert.Single(app.Chat.Pings);
        Assert.Empty(app.Services.GetRequiredService<WaitList>().All);
    }

    [Fact]
    public async Task Many_people_are_pinged_in_several_messages()
    {
        var app = await BotAppAsync();
        app.Spt.State = ServerState.Stopped;
        for (ulong user = 1; user <= 200; user++) await app.Chat.AskAsync("notify", "server", user: user);
        Assert.Contains("Too many people", (await app.Chat.AskAsync("notify", "server", user: 201)).Message.Text);
        Assert.Equal("You will be pinged here", (await app.Chat.AskAsync("notify", "server", user: 7)).Message.Title); // Waits already.
        app.Spt.State = ServerState.Running;
        await PingAsync(app);
        Assert.Equal([50, 50, 50, 50], app.Chat.Pings.Select(ping => ping.Users.Count));
    }

    [Fact]
    public async Task Without_headless_clients_nobody_can_wait_for_one()
    {
        var app = await BotAppAsync();
        Assert.Contains("has no headless clients", (await app.Chat.AskAsync("notify", "headless")).Message.Text);
    }

    [WindowsFact]
    public async Task Whoever_waits_for_a_headless_client_is_pinged_when_one_is_free()
    {
        var app = await BotAppAsync(app: HeadlessApp());
        await CopyAsync(app);
        var id = await CreateAsync(app);
        var fleet = app.Services.GetRequiredService<HeadlessFleet>();
        await HeadlessWhenAsync(app, _ => app.Headless!.IsRunning(id));
        Assert.NotEqual(HeadlessState.Ready, fleet.View(id).State);
        Assert.Equal("You will be pinged here", (await app.Chat.AskAsync("notify", "headless")).Message.Title);
        await PingAsync(app);
        Assert.Empty(app.Chat.Pings);

        app.HeadlessFika.Connected = new Dictionary<string, int> { [app.Services.GetRequiredService<HeadlessStore>().Load().Clients.Single().ProfileId!] = 0 };
        await HeadlessWhenAsync(app, _ => fleet.View(id).State == HeadlessState.Ready);
        await PingAsync(app);
        Assert.Equal("🟢 A headless client is free", Assert.Single(app.Chat.Pings).Message.Title);
        Assert.Equal("A headless client is free already", (await app.Chat.AskAsync("notify", "headless")).Message.Title);
    }

    [Fact]
    public async Task Discord_offers_what_to_wait_for()
    {
        var app = await BotAppAsync();
        var info = app.Chat.Registered[0].Single(info => info.Name == "notify");
        Assert.True(info.IsPrivate);
        var option = ((SlashCommandProperties)DiscordPlatform.Build([info]).Single()).Options.Value.Single();
        Assert.Equal(["server", "headless", "nothing"], option.Choices.Select(choice => choice.Value));
    }

    // ---- /leaderboard ----

    [Fact]
    public async Task The_leaderboard_leaves_out_who_is_hidden()
    {
        var app = await BotAppAsync();
        Assert.Equal("Nobody has finished a raid yet.", (await app.Chat.AskAsync("leaderboard")).Message.Text);
        var (sam, kim) = (Player(app, 1, "Sam", 9), Player(app, 2, "Kim", 20));
        Player(app, 3, "headless_1", 30, "headless_1");
        Assert.Equal("**1.** Kim, level 20: 4 raids, 25% survived, 8 kills\n**2.** Sam, level 9: 4 raids, 25% survived, 8 kills", (await app.Chat.AskAsync("leaderboard")).Message.Text);

        var page = (await app.GetAsync("discord")).Json;
        Assert.Equal([("Kim", kim), ("Sam", sam)], Items(page, "players").Select(player => (Text(player, "name"), Text(player, "id"))));
        Assert.Empty(Items(page.GetProperty("settings"), "hidden"));
        var saved = await app.PostAsync("discord/save", Hiding(kim));
        Assert.Equal([kim], Items(saved.Json.GetProperty("settings"), "hidden").Select(id => id.GetString()));
        Assert.DoesNotContain("Kim", (await app.Chat.AskAsync("leaderboard")).Message.Text);
        Assert.Equal(HttpStatusCode.BadRequest, (await app.PostAsync("discord/save", Hiding("690000000000000000000009"))).Code);
    }

    [Fact]
    public async Task A_player_stays_hidden_while_the_profile_cannot_be_read()
    {
        var app = await BotAppAsync();
        var (sam, kim) = (Player(app, 1, "Sam", 9), Player(app, 2, "Kim", 20));
        await app.PostAsync("discord/save", Hiding(kim));
        File.Delete(Path.Combine(app.Paths.Profiles, kim + ".json"));
        await app.PostAsync("discord/save", Hiding(sam));
        await app.PostAsync("discord/save", BotChoice()); // A page from before the update does not know of it.
        Player(app, 2, "Kim", 20);
        Assert.Equal("Nobody has finished a raid yet.", (await app.Chat.AskAsync("leaderboard")).Message.Text);
        await app.PostAsync("discord/save", Hiding());
        Assert.Contains("Kim", (await app.Chat.AskAsync("leaderboard")).Message.Text);
    }

    [Fact]
    public async Task Settings_from_the_version_before_still_work()
    {
        var app = App().WithFika();
        Directory.CreateDirectory(app.Paths.DataDir);
        File.WriteAllText(Path.Combine(app.Paths.DataDir, "discord.json"),
            """{ "server": 1000, "statusChannel": 2001, "newsChannel": null, "playerRoles": [3001], "controlRoles": [], "muted": ["raids"], "address": null }""");
        await app.SignedInAsync();
        var settings = (await app.GetAsync("discord")).Json.GetProperty("settings");
        Assert.Equal(("1000", "2001"), (Text(settings, "server"), Text(settings, "statusChannel")));
        Assert.Equal(JsonValueKind.Array, settings.GetProperty("hidden").ValueKind);
    }

    private static object Hiding(params string[] hidden) => new { server = "1000", statusChannel = "2001", newsChannel = "2002", playerRoles = new[] { "3001" }, controlRoles = new[] { "3002" }, hidden };
}
