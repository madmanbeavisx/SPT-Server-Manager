using System.Net;
using System.Text.Json;
using Discord;
using Manager.Core.Chat;
using Manager.Core.Mods;
using Manager.Core.Server;
using Manager.Core.Watching;
using Manager.Web;
using Manager.Web.Chat;
using Manager.Web.News;
using Microsoft.Extensions.DependencyInjection;

namespace Manager.Tests;

public sealed partial class ApiTests
{
    private static readonly ulong[] AsAdmin = [FakeChat.AdminRole], AsPlayer = [FakeChat.PlayerRole];

    private static object BotChoice(string? status = "2001", string? news = "2002", string[]? players = null, string[]? control = null, string[]? muted = null, string? address = "http://203.0.113.5:8080/") =>
        new { server = "1000", statusChannel = status, newsChannel = news, playerRoles = players ?? ["3001"], controlRoles = control ?? ["3002"], muted, address };

    private static BotService Bot(ManagerApp app) => app.Services.GetRequiredService<BotService>();

    /// <summary>A panel whose bot is connected and set up. Its status channel was shown once.</summary>
    private async Task<ManagerApp> BotAppAsync(object? choice = null, ManagerApp? app = null)
    {
        app = await (app ?? App().WithFika()).SignedInAsync();
        Assert.Equal(HttpStatusCode.OK, (await app.PostAsync("discord/token", new { token = FakeChat.GoodToken })).Code);
        await Bot(app).UpdateAsync(default);
        var saved = await app.PostAsync("discord/save", choice ?? BotChoice());
        Assert.True(saved.Code == HttpStatusCode.OK, saved.Json.ToString());
        await LookAsync(app);
        await Bot(app).UpdateAsync(default);
        return app;
    }

    // ---- Setting it up ----

    [Fact]
    public async Task The_token_goes_in_and_never_out()
    {
        var app = await BotAppAsync();
        var page = await app.GetAsync("discord");
        Assert.True(page.Json.GetProperty("hasToken").GetBoolean());
        Assert.Equal("connected", Text(page.Json, "state"));
        Assert.Contains("client_id=77&scope=bot+applications.commands&permissions=2251799813770256", Text(page.Json, "invite"));
        Assert.DoesNotContain("aaaaaaaa", page.Json.ToString());
        Assert.DoesNotContain(app.Logs.Lines, line => line.Contains("aaaaaaaa"));
        var file = Path.Combine(app.Paths.DataDir, "discord-token");
        Assert.Equal(FakeChat.GoodToken, File.ReadAllText(file));
        if (!OperatingSystem.IsWindows()) Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(file));

        Assert.False((await app.PostAsync("discord/remove")).Json.GetProperty("hasToken").GetBoolean());
        Assert.False(File.Exists(file));
        Assert.Equal(ChatState.Off, app.Chat.State);
    }

    [Theory]
    [InlineData("")]
    [InlineData("hello")]
    [InlineData("https://discord.com/api/webhooks/1234567890/aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa")]
    public async Task What_is_no_token_is_refused(string token)
    {
        var app = await App().WithFika().SignedInAsync();
        Assert.Equal(HttpStatusCode.BadRequest, (await app.PostAsync("discord/token", new { token })).Code);
        Assert.Equal(0, app.Chat.Connects);
    }

    [Fact]
    public async Task A_refused_token_is_not_tried_again()
    {
        var app = await App().WithFika().SignedInAsync();
        app.Chat.RefusedToken = FakeChat.GoodToken;
        await app.PostAsync("discord/token", new { token = FakeChat.GoodToken });
        for (var i = 0; i < 5; i++)
        {
            await Bot(app).UpdateAsync(default);
            app.Time.Advance(TimeSpan.FromMinutes(5));
        }
        Assert.Equal(1, app.Chat.Connects);
        Assert.Equal("tokenRefused", Text((await app.GetAsync("discord")).Json, "state"));
    }

    [Fact]
    public async Task Only_channels_and_roles_of_the_server_can_be_chosen()
    {
        var app = await BotAppAsync();
        foreach (var wrong in new[]
                 {
                     BotChoice(status: "5"), BotChoice(control: ["1000"]), BotChoice(muted: ["nonsense"]), BotChoice(muted: ["7"]),
                     BotChoice(address: "javascript:alert(1)"), BotChoice(address: "http://a.test/x?y"),
                 })
            Assert.Equal(HttpStatusCode.BadRequest, (await app.PostAsync("discord/save", wrong)).Code);
        Assert.Equal("http://203.0.113.5:8080", Text((await app.GetAsync("discord")).Json.GetProperty("settings"), "address"));
    }

    [Fact]
    public async Task Missing_permissions_are_named()
    {
        var app = await BotAppAsync();
        app.Chat.Channels[0] = app.Chat.Channels[0] with { Lacks = [ChatRight.Pin, ChatRight.Manage] };
        app.Chat.Channels[1] = app.Chat.Channels[1] with { Lacks = [ChatRight.Pin, ChatRight.Embed] };
        var troubles = Items((await app.GetAsync("discord")).Json, "troubles").Select(line => line.GetString()!).ToList();
        Assert.Contains(troubles, line => line.EndsWith("the bot lacks: Pin Messages, Manage Channel."));
        Assert.Contains("In #news the bot lacks: Embed Links.", troubles);
    }

    [Fact]
    public async Task Another_channel_ends_the_trouble_with_the_old_one()
    {
        var app = await BotAppAsync();
        app.Chat.Channels.RemoveAt(1);
        app.Services.GetRequiredService<NewsHub>().Publish(new ServerUp());
        await Bot(app).SendNewsAsync(default);
        Assert.Contains("The channel for news is gone", (await app.GetAsync("discord")).Json.GetProperty("troubles").ToString());

        var saved = await app.PostAsync("discord/save", BotChoice(news: null));
        Assert.Empty(Items(saved.Json, "troubles"));
    }

    // ---- The status channel ----

    [Fact]
    public async Task The_status_channel_has_one_pinned_message_that_is_edited()
    {
        var app = await BotAppAsync();
        var id = Assert.Single(app.Chat.Messages).Key;
        Assert.Equal([id], app.Chat.Pinned);
        Assert.Equal(["🟢server-status"], app.Chat.Names);

        await Bot(app).UpdateAsync(default);
        Assert.Equal(0, app.Chat.Edits); // Nothing is new.
        app.Time.Advance(TimeSpan.FromSeconds(56));
        await Bot(app).UpdateAsync(default);
        Assert.Equal(1, app.Chat.Edits); // Last checked.
        app.Spt.State = ServerState.Stopped;
        await Bot(app).UpdateAsync(default);
        Assert.Equal("🔴 The server is down", app.Chat.Messages[id].Message.Title);
        Assert.Single(app.Chat.Names); // Not red yet.
        app.Time.Advance(TimeSpan.FromMinutes(2));
        await Bot(app).UpdateAsync(default);
        Assert.Equal(["🟢server-status", "🔴server-status"], app.Chat.Names);
    }

    [Fact]
    public async Task A_deleted_status_message_is_made_again()
    {
        var app = await BotAppAsync();
        app.Chat.Messages.Clear();
        app.Time.Advance(TimeSpan.FromMinutes(1));
        await Bot(app).UpdateAsync(default);
        Assert.Equal(2, app.Chat.Pinned.Count);
        Assert.Single(app.Chat.Messages);
        Assert.Empty(Bot(app).Troubles);
    }

    [Fact]
    public async Task Trouble_with_Discord_is_shown_until_it_is_over()
    {
        var app = await BotAppAsync();
        app.Time.Advance(TimeSpan.FromMinutes(1));
        app.Chat.Trouble = new ChatException(ChatTrouble.NotAllowed, "The bot is not allowed to.");
        await Bot(app).UpdateAsync(default);
        Assert.Equal(["The status channel could not be updated. The bot is not allowed to."], Bot(app).Troubles);
        app.Chat.Trouble = null;
        await Bot(app).UpdateAsync(default);
        Assert.Empty(Bot(app).Troubles);
    }

    [Fact]
    public async Task The_channel_turns_red_when_the_manager_closes()
    {
        var app = await BotAppAsync();
        await Bot(app).CloseAsync();
        Assert.Equal("🔴server-status", app.Chat.Names[^1]);
        Assert.Equal("🔴 The server is down", app.Chat.Messages.Single().Value.Message.Title);
        Assert.Equal(ChatState.Off, app.Chat.State);
        await Bot(app).UpdateAsync(default);
        Assert.Equal(ChatState.Off, app.Chat.State); // It stays closed.
    }

    // ---- News ----

    [Fact]
    public async Task News_are_sent_unless_they_are_turned_off()
    {
        var app = await BotAppAsync(BotChoice(muted: ["raids"]));
        var hub = app.Services.GetRequiredService<NewsHub>();
        hub.Publish(new ServerUp());
        hub.Publish(new RaidStarted(new GameRaid("r", "x", null, null, 1)));
        hub.Publish(new RestartComing(10, null));
        await Bot(app).SendNewsAsync(default);
        Assert.Equal(["🟢 The server is up", "🟡 The server restarts in 10 minutes"], app.Chat.TitlesIn(FakeChat.News));
    }

    [Fact]
    public async Task News_wait_for_the_connection_but_not_for_long()
    {
        var app = await BotAppAsync();
        var hub = app.Services.GetRequiredService<NewsHub>();
        app.Chat.State = ChatState.Connecting;
        hub.Publish(new ServerCrashed());
        app.Time.Advance(TimeSpan.FromMinutes(9));
        for (var i = 0; i < 150; i++) hub.Publish(new ServerUp());
        hub.Publish(new ServerStopped(null));
        await Bot(app).SendNewsAsync(default);
        Assert.Empty(app.Chat.TitlesIn(FakeChat.News));
        app.Chat.State = ChatState.Connected;
        await Bot(app).SendNewsAsync(default);
        var titles = app.Chat.TitlesIn(FakeChat.News);
        Assert.Equal(100, titles.Count); // The oldest were dropped.
        Assert.Equal("🔴 The server was stopped", titles[^1]);

        app.Chat.State = ChatState.Connecting;
        hub.Publish(new ServerCrashed());
        app.Time.Advance(TimeSpan.FromMinutes(11));
        app.Chat.State = ChatState.Connected;
        await Bot(app).SendNewsAsync(default);
        Assert.Equal(100, app.Chat.TitlesIn(FakeChat.News).Count);
    }

    [Fact]
    public async Task Each_update_is_told_once()
    {
        var app = WithFiles(App(), Mod(1, "One"));
        app.Forge.Updates[1] = ApiForge.Version(1, "2.0.0");
        await BotAppAsync(app: app);
        var (heard, watch) = (Hear(app), app.Services.GetRequiredService<UpdateWatch>());
        await app.PostAsync("updates/check");
        await watch.LookAsync(default);
        Assert.Equal(("One", "1.0.0", "2.0.0"), Assert.IsType<UpdatesFound>(Assert.Single(heard)).Mods.Select(mod => (mod.Name, mod.From, mod.To)).Single());
        app.Time.Advance(TimeSpan.FromHours(25));
        await watch.LookAsync(default);
        Assert.Single(heard);
        app.Forge.Updates[1] = ApiForge.Version(1, "2.1.0");
        await app.PostAsync("updates/check");
        app.Time.Advance(TimeSpan.FromHours(25));
        await app.PostAsync("updates/check");
        await watch.LookAsync(default);
        Assert.Equal(2, heard.Count);
    }

    // ---- Commands ----

    [Fact]
    public async Task Everyone_may_ask_how_things_are()
    {
        var app = WithFiles(App(), Mod(1, "On*e"), Mod(2, "Two"), Mod(3, "Two and a half"));
        app.Forge.Notes[2] = [new("1.0.0", "<p>First @everyone</p>")];
        await BotAppAsync(app: app);
        app.Game.View = new GameView([new("p", "Sam", 7, "Woods")], [new GameRaid("r", "Sam", null, "Woods", 1)], true);
        app.Time.Advance(TimeSpan.FromSeconds(10));
        await LookAsync(app);

        Assert.Equal("🟢 The server is up", (await app.Chat.AskAsync("status")).Message.Title);
        Assert.Equal("• Sam, level 7, Woods", (await app.Chat.AskAsync("players")).Message.Text);
        Assert.StartsWith("• Woods, Sam, 1 player, started <t:", (await app.Chat.AskAsync("raids")).Message.Text);
        Assert.Contains(@"[On\*e](https://sp-mod.com/mod/1/mod) 1.0.0", (await app.Chat.AskAsync("mods")).Message.Text);
        Assert.StartsWith("All mods are up to date.", (await app.Chat.AskAsync("updates")).Message.Text);
        Assert.Equal("No changes are waiting.", (await app.Chat.AskAsync("queue")).Message.Text);
        Assert.Contains(@"First \@everyone", (await app.Chat.AskAsync("changelog", "two")).Message.Text);
        Assert.Contains("There is no changelog", (await app.Chat.AskAsync("changelog", "half")).Message.Text);
        Assert.Contains("There is no mod with this name.", (await app.Chat.AskAsync("changelog", "x")).Message.Text);
        Assert.StartsWith("Several have this", (await app.Chat.AskAsync("changelog", "tw")).Message.Text);
    }

    [Fact]
    public async Task Nobody_controls_anything_without_a_chosen_role()
    {
        var app = await BotAppAsync(BotChoice(players: [], control: []));
        foreach (var info in app.Chat.Registered[0].Where(info => info.Access != CommandAccess.Everyone))
            Assert.Contains("You do not have a role", (await app.Chat.AskAsync(info.Name, "x", 5, [FakeChat.AdminRole, FakeChat.PlayerRole, FakeChat.Server])).Message.Text);
        Assert.Equal(["start"], app.Spt.Calls);
        Assert.Empty(app.Game.Said);
    }

    [Fact]
    public async Task Players_may_join_but_not_control()
    {
        var app = await BotAppAsync();
        var code = Text(await app.StatusAsync(), "packCode");
        Assert.Contains((await app.Chat.AskAsync("join", roles: AsPlayer)).Message.Fields, field => field.Text.StartsWith($"http://203.0.113.5:8080/pack/{code}"));
        Assert.Contains("You do not have a role", (await app.Chat.AskAsync("join")).Message.Text);
        Assert.Contains("You do not have a role", (await app.Chat.AskAsync("server stop", roles: AsPlayer)).Message.Text);
        Assert.All(app.Chat.Registered[0].Where(info => info.Access != CommandAccess.Everyone), info => Assert.True(info.IsPrivate));
    }

    [Fact]
    public async Task A_stop_asks_first_and_shows_the_raids()
    {
        var app = await BotAppAsync();
        app.Game.View = new GameView([new("p", "Sam", 7, "Woods")], [new GameRaid("r", "Sam", null, "Woods", 1)], true);
        var question = await app.Chat.AskAsync("server stop", roles: AsAdmin);
        Assert.Equal(["• Woods, Sam, 1 player", "Sam"], question.Message.Fields.Select(field => field.Text));
        Assert.Equal(["start"], app.Spt.Calls);

        Assert.Contains("Only the person who asked", (await app.Chat.PressAsync(question.Button!, AsAdmin, user: 2)).Message.Text);
        var both = await Task.WhenAll(app.Chat.PressAsync(question.Button!, AsAdmin), app.Chat.PressAsync(question.Button!, AsAdmin));
        Assert.Single(both, answer => answer.Message.Title == "The server was stopped");
        Assert.Contains("too old", (await app.Chat.PressAsync(question.Button!, AsAdmin)).Message.Text);
        Assert.Equal(["start", "stop"], app.Spt.Calls);
        Assert.Equal("Al*ex", app.Services.GetRequiredService<OperationGate>().By);
    }

    [Fact]
    public async Task The_role_is_checked_again_at_the_button_and_the_button_ends()
    {
        var app = await BotAppAsync();
        var question = await app.Chat.AskAsync("server restart", roles: AsAdmin);
        Assert.Contains("You do not have a role", (await app.Chat.PressAsync(question.Button!)).Message.Text);
        question = await app.Chat.AskAsync("server restart", roles: AsAdmin);
        app.Time.Advance(TimeSpan.FromSeconds(60));
        Assert.Contains("too old", (await app.Chat.PressAsync(question.Button!, AsAdmin)).Message.Text);
        Assert.Equal(["start"], app.Spt.Calls);
        question = await app.Chat.AskAsync("server restart", roles: AsAdmin);
        Assert.Equal("The server is restarting", (await app.Chat.PressAsync(question.Button!, AsAdmin)).Message.Title);
        Assert.Equal(["start", "stop", "start"], app.Spt.Calls);
    }

    [Fact]
    public async Task Commands_are_refused_while_mods_are_changed()
    {
        var app = await BotAppAsync();
        var release = new TaskCompletionSource();
        var busy = app.Services.GetRequiredService<OperationGate>().Begin(Operation.Change(), () => { }, _ => release.Task);
        var question = await app.Chat.AskAsync("server stop", roles: AsAdmin);
        Assert.Contains("The mods are being changed", (await app.Chat.PressAsync(question.Button!, AsAdmin)).Message.Text);
        release.SetResult();
        await busy;
        Assert.Equal(["start"], app.Spt.Calls);
    }

    [Fact]
    public async Task Another_server_gets_no_answers()
    {
        var app = await BotAppAsync();
        Assert.Contains("another Discord server", (await app.Chat.AskAsync("status", server: 5)).Message.Text);
        Assert.Contains("another Discord server", (await app.Chat.AskAsync("server stop", roles: AsAdmin, server: 0)).Message.Text);
    }

    [Fact]
    public async Task Restarts_and_messages_in_the_game_work_from_Discord()
    {
        var app = await BotAppAsync();
        Assert.Equal("The server restarts in 10 minutes", (await app.Chat.AskAsync("restart-in", number: 10, roles: AsAdmin)).Message.Title);
        Assert.Contains("already", (await app.Chat.AskAsync("restart-in", number: 5, roles: AsAdmin)).Message.Text);
        Assert.Equal("The restart was canceled", (await app.Chat.AskAsync("restart-cancel", roles: AsAdmin)).Message.Title);
        Assert.Equal("Nobody got the message", (await app.Chat.AskAsync("say", "Hello", roles: AsAdmin)).Message.Title);
        app.Game.View = new GameView([new("p", "Sam", 7, null)], [], false);
        Assert.Equal("1 player got the message", (await app.Chat.AskAsync("say", "Hello", roles: AsAdmin)).Message.Title);
        Assert.Equal("Al*ex: Hello", app.Game.Said.Last());
        Assert.Contains("Write 1 to 200", (await app.Chat.AskAsync("say", new string('x', 201), roles: AsAdmin)).Message.Text);
        Assert.Contains("There is no headless client", (await app.Chat.AskAsync("headless stop", "x", roles: AsAdmin)).Message.Text);
    }

    [WindowsFact]
    public async Task Headless_clients_are_controlled_from_Discord()
    {
        var app = await BotAppAsync(app: HeadlessApp());
        await CopyAsync(app);
        var id = await CreateAsync(app);
        await HeadlessWhenAsync(app, _ => app.Headless!.IsRunning(id));
        var question = await app.Chat.AskAsync("headless stop", "raid host", roles: AsAdmin);
        Assert.Equal("Stop Raid host 1?", question.Message.Title);
        Assert.Equal("Raid host 1 was stopped", (await app.Chat.PressAsync(question.Button!, AsAdmin)).Message.Title);
        Assert.False(app.Headless!.IsRunning(id));
        Assert.Equal("Raid host 1 is starting", (await app.Chat.AskAsync("headless start", "1", roles: AsAdmin)).Message.Title);
    }

    // ---- What Discord's library makes of it ----

    [Fact]
    public async Task Discord_accepts_the_shape_of_all_commands()
    {
        var app = await BotAppAsync();
        var built = DiscordPlatform.Build(app.Chat.Registered[0]).Cast<SlashCommandProperties>().ToDictionary(command => command.Name.Value);
        Assert.Equal(["changelog", "headless", "join", "leaderboard", "mods", "notify", "players", "queue", "raids", "restart-cancel", "restart-in", "say", "server", "status", "updates"], built.Keys.Order());
        Assert.Equal(["start", "stop", "restart"], built["server"].Options.Value.Select(option => option.Name));
        Assert.Equal((1d, 240d), built["restart-in"].Options.Value.Single() is var minutes ? (minutes.MinValue, minutes.MaxValue) : default);
    }

    [Fact]
    public void Discord_accepts_the_largest_messages()
    {
        var many = Enumerable.Range(0, 300).Select(_ => new string('*', 80)).ToList();
        var embed = DiscordPlatform.Embed(new ChatMessage(new string('x', 80), TextList.Write(many.Select(name => ChatText.Plain(name)), 300), ChatColor.Blue, [new("a", "b")]));
        Assert.Contains(" more", embed.Description);
    }
}
