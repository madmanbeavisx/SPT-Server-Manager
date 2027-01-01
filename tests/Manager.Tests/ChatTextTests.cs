using Manager.Core;
using Manager.Core.Chat;
using Manager.Core.Forge;
using Manager.Core.GitHub;
using Manager.Core.Mods;
using Manager.Core.Restarts;
using Manager.Core.Server;
using Manager.Core.Watching;

namespace Manager.Tests;

public sealed class ChatTextTests : IDisposable
{
    private static readonly DateTimeOffset Now = new(2027, 1, 1, 12, 0, 0, TimeSpan.Zero);

    private readonly string _temp = Directory.CreateTempSubdirectory("chat-tests-").FullName;
    private readonly ApiForge _forge;
    private readonly FakeGitHub _github;
    private readonly Changelogs _changelogs;
    private readonly EventTexts _texts;
    private readonly CancellationToken _ct = CancellationToken.None;

    public ChatTextTests()
    {
        _forge = new ApiForge(_temp);
        _github = new FakeGitHub(new ManagerPaths(_temp, _temp));
        _changelogs = new Changelogs(_forge, _github);
        _texts = new EventTexts(_changelogs);
    }

    public void Dispose() => Directory.Delete(_temp, true);

    private static InstalledMod Mod(int id, string version = "1.0", string name = "A mod", GitHubSource? source = null) =>
        new(id, "g", name, version, 1, false, [], [], [], source);

    // ---- Safe texts ----

    [Theory]
    [InlineData("@everyone", @"\@everyone")]
    [InlineData("<@123> **x**", @"\<\@123\> \*\*x\*\*")]
    [InlineData("[a](https://x.test)", @"\[a\](https\://x.test)")]
    [InlineData("two\n lines\u0007", "two lines")]
    public void Names_of_others_do_nothing_in_Discord(string name, string shown) => Assert.Equal(shown, ChatText.Plain(name));

    [Fact]
    public void Long_names_are_cut_but_not_through_an_emoji()
    {
        Assert.Equal("abc…", ChatText.Plain("abcdef", 4));
        Assert.Equal("ab…", ChatText.Plain("ab🎮def", 4));
    }

    [Fact]
    public void Html_becomes_lines()
    {
        const string html = "<h2>Compatible &amp; tested</h2>\n<ul>\n<li>Tweaked <b>ping</b>\nand more</li>\n<li><p>Two</p></li><li></li></ul><p>a<br/>b</p><script>x<y</script><!-- c -->1 < 2";
        Assert.Equal("Compatible & tested\n• Tweaked ping and more\n• Two\na\nb\n1 \\< 2", NotesText.FromHtml(html));
        Assert.Equal(@"\@everyone \<\@5\>", NotesText.FromHtml("<p>@everyone &lt;@5&gt;</p>"));
    }

    [Fact]
    public void Markdown_becomes_lines() => Assert.Equal(
        "Changes\n• First fix\n• See here\nDone", NotesText.FromMarkdown("## Changes\r\n\r\n* **First** fix\r\n- See [here](https://x.test/a_b)\r\n<!-- hidden -->\r\n`Done`"));

    // ---- Changelogs ----

    [Fact]
    public async Task An_update_over_several_versions_has_the_notes_of_each()
    {
        _forge.Notes[5] = [new("1.0", "<p>Old</p>"), new("1.3", "<p>Too new</p>"), new("1.2", "<p>Second</p>"), new("1.1", "<p>First</p>")];
        Assert.Equal("**1.2**\nSecond\n**1.1**\nFirst", await _changelogs.ReadAsync(Mod(5), "1.0", "1.2", _ct));
        Assert.Equal("**1.3**\nToo new", await _changelogs.ReadAsync(Mod(5), null, null, _ct));
        Assert.Equal("**1.0**\nOld", await _changelogs.ReadAsync(Mod(5), null, "1.0", _ct));
    }

    [Fact]
    public async Task Only_the_five_newest_versions_are_told()
    {
        _forge.Notes[5] = Enumerable.Range(1, 9).Select(n => new ReleaseNotes($"1.{n}", $"<p>Note {n}</p>")).ToArray();
        var text = await _changelogs.ReadAsync(Mod(5), "1.1", "1.9", _ct);
        Assert.Contains("Note 5", text);
        Assert.DoesNotContain("Note 4", text);
    }

    [Fact]
    public async Task A_long_changelog_is_cut_at_a_line()
    {
        _forge.Notes[5] = [new("1.1", string.Concat(Enumerable.Repeat("<li>" + new string('x', 97) + "</li>", 50)))];
        var text = (await _changelogs.ReadAsync(Mod(5), "1.0", "1.1", _ct))!;
        Assert.InRange(text.Length, 800, Changelogs.Longest);
        Assert.EndsWith("x\n…", text);
        _forge.Notes[6] = [new("1.1", new string('y', 5000))];
        Assert.InRange((await _changelogs.ReadAsync(Mod(6), "1.0", "1.1", _ct))!.Length, 5, Changelogs.Longest);
    }

    [Fact]
    public async Task GitHub_has_the_notes_of_one_release()
    {
        _github.Release("me/mod", "v1.0");
        _github.Release("me/mod", "v2.0");
        _github.Notes["v1.0"] = "one";
        _github.Notes["v2.0"] = "two";
        var mod = Mod(-1, source: new GitHubSource("me", "mod", "v1.0", "mod.zip"));
        Assert.Equal("**1.0**\none", await _changelogs.ReadAsync(mod, null, "1.0", _ct));
        Assert.Equal("**2.0**\ntwo", await _changelogs.ReadAsync(mod, "1.0", "2.0", _ct));
    }

    [Fact]
    public async Task There_may_be_no_changelog()
    {
        Assert.Null(await _changelogs.ReadAsync(Mod(-1), "1.0", "1.1", _ct)); // Uploaded.
        Assert.Null(await _changelogs.ReadAsync(Mod(5), "1.0", "1.1", _ct)); // Nothing written.
        _forge.Down = true;
        Assert.Null(await _changelogs.ReadAsync(Mod(5), "1.0", "1.1", _ct));
    }

    // ---- Announcements ----

    [Fact]
    public async Task Every_event_has_a_text_and_a_kind()
    {
        var raid = new GameRaid("r", "A*lex", null, "Customs", 2);
        var texts = new List<string>();
        foreach (var news in new ServerEvent[]
                 {
                     new ServerUp(), new ServerStopped("Al_ex"), new ServerStopped(null), new ServerRestarting(null), new ServerCrashed(),
                     new RaidStarted(raid), new RaidEnded(raid with { Map = null }, TimeSpan.FromMinutes(61)), new RestartComing(1, null),
                     new RestartWaits(60), new RestartCanceled("Sam"), new RestartFailed("Because."),
                 })
        {
            var message = await _texts.WriteAsync(news, _ct);
            texts.Add($"{EventTexts.KindOf(news)}: {message.Title} / {message.Text}");
        }
        Assert.Equal([
            "Server: 🟢 The server is up / ", @"Server: 🔴 The server was stopped / By Al\_ex", "Server: 🔴 The server was stopped / ",
            "Server: 🟡 The server is restarting / ", "Server: 🔴 The server stopped unexpectedly / ",
            "Raids: Raid started: Customs / Host: A\\*lex\n2 players", "Raids: Raid ended: unknown map / Host: A\\*lex\n2 players\nLength: 1 hour 1 minute",
            "Restarts: 🟡 The server restarts in 1 minute / ", "Restarts: The restart waits for a raid to end / It waits at most 60 minutes.",
            "Restarts: The restart was canceled / By Sam", "Restarts: The server could not be restarted / Because.",
        ], texts);
    }

    [Fact]
    public async Task Changed_mods_are_listed_with_their_changelogs()
    {
        _forge.Notes[5] = [new("1.1", "<p>Better</p>")];
        var message = await _texts.WriteAsync(new ModsChanged([
            new(7, "Added", null, "2.0", Mod(7)), new(-1, "Gone", "1.0", null, Mod(-1)), new(5, "Newer", "1.0", "1.1", Mod(5))]), _ct);
        Assert.Equal("• Added: [Added](https://sp-mod.com/mod/7/mod) 2.0\n• Removed: Gone\n• [Newer](https://sp-mod.com/mod/5/mod): 1.0 → 1.1", message.Text);
        Assert.Equal([new("What is new in Newer", "**1.1**\nBetter")], message.Fields);
    }

    [Fact]
    public async Task Many_mods_do_not_make_the_message_too_long()
    {
        var mods = Enumerable.Range(1, 200).Select(n => new ModNews(n, new string('*', 200), "1.0", "1.1", Mod(n))).ToList();
        foreach (var n in Enumerable.Range(1, 200)) _forge.Notes[n] = [new("1.1", new string('_', 9000))];
        var message = await _texts.WriteAsync(new UpdatesFound(mods), _ct);
        Assert.True(message.Title.Length <= 256 && message.Text!.Length <= 4096, $"{message.Text!.Length}");
        Assert.All(message.Fields, field => Assert.True(field.Name.Length <= 256 && field.Text.Length <= 1024));
        Assert.True(message.Title.Length + message.Text.Length + message.Fields.Sum(f => f.Name.Length + f.Text.Length) <= 6000);
    }

    // ---- The status message ----

    private static ServerFacts Facts(ServerState state = ServerState.Running) => new(Now, state, Now, "5.0.1", "3.0.0", [], [], null, null);

    [Fact]
    public void The_status_message_shows_how_everything_is()
    {
        var message = StatusCard.Write(Facts() with
        {
            Game = [new("1", "A_lex", 5, null), new("2", "Sam", 6, "Customs")],
            Raids = [(new GameRaid("r", "Headless 1", "h", "Customs", 1), Now)],
            Headless = (1, 2),
            Restart = new RestartView(Now.AddHours(1), null, false, false),
        });
        Assert.Equal(("🟢 The server is up", "SPT 5.0.1, Fika 3.0.0"), (message.Title, message.Text));
        var at = Now.ToUnixTimeSeconds();
        Assert.Equal([
            new("Up since", $"<t:{at}:f>"), new("Players (2)", @"A\_lex, Sam"), new("Raids", $"Customs, Headless 1, 1 player, started <t:{at}:R>"),
            new("Headless clients", "1 free, 2 in a raid"), new("Next restart", $"<t:{at + 3600}:f> (<t:{at + 3600}:R>)"), new("Last checked", $"<t:{at}:R>"),
        ], message.Fields);
    }

    [Theory]
    [InlineData(ServerState.Stopped, "🔴")]
    [InlineData(ServerState.Failed, "🔴")]
    [InlineData(ServerState.Starting, "🟡")]
    [InlineData(ServerState.Stopping, "🟡")]
    public void A_server_that_does_not_run_has_no_players(ServerState state, string circle)
    {
        var message = StatusCard.Write(Facts(state));
        Assert.StartsWith(circle, message.Title);
        Assert.Equal(["Last checked"], message.Fields.Select(field => field.Name));
    }

    [Fact]
    public void Not_known_is_not_nobody()
    {
        Assert.Equal("Not known", StatusCard.Players(null).Text);
        Assert.Equal("Nobody", StatusCard.Players([]).Text);
        Assert.True(StatusCard.Players(Enumerable.Range(0, 200).Select(n => new GamePlayer("", new string('*', 80), 1, null)).ToList()).Text.Length <= 1024);
    }

    // ---- The channel's name ----

    [Fact]
    public void The_channel_turns_red_after_two_minutes_and_green_at_once()
    {
        var name = new ChannelName();
        Assert.Equal("🟢server-status", name.Next("status", true, Now));
        Assert.Null(name.Next(ChannelName.Up, true, Now));
        Assert.Null(name.Next(ChannelName.Up, false, Now));
        Assert.Null(name.Next(ChannelName.Up, false, Now.AddSeconds(119)));
        Assert.Equal("🔴server-status", name.Next(ChannelName.Up, false, Now.AddSeconds(120)));
        Assert.Equal(ChannelName.Up, name.Next(ChannelName.Down, true, Now.AddSeconds(121)));
        Assert.Equal(ChannelName.Down, name.Next(ChannelName.Up, false, Now.AddSeconds(122), closing: true));
    }

    [Fact]
    public void The_third_change_has_to_wait()
    {
        var name = new ChannelName();
        name.Renamed(Now);
        name.Renamed(Now.AddMinutes(4));
        Assert.Null(name.Next(ChannelName.Down, true, Now.AddMinutes(9)));
        Assert.Equal(ChannelName.Up, name.Next(ChannelName.Down, true, Now.AddMinutes(10)));
        name.Refused(Now.AddMinutes(10));
        Assert.Null(name.Next(ChannelName.Down, true, Now.AddMinutes(19)));
        Assert.Equal(ChannelName.Up, name.Next(ChannelName.Down, true, Now.AddMinutes(20)));
    }
}
