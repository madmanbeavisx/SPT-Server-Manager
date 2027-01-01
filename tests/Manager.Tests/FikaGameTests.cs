using System.Collections.Concurrent;
using Manager.Core;
using Manager.Core.Server;

namespace Manager.Tests;

public sealed class FikaGameTests : IDisposable
{
    private const string Players = """
        {"players":[{"profileId":"p1","nickname":"zoe","level":12,"location":3},{"profileId":"p2","nickname":"Adam","level":3,"location":0},
        {"profileId":"h1","nickname":"headless_1","level":1,"location":3}]}
        """;
    private const string Headless = """{"headlessClients":[{"profileId":"h1"}]}""";

    private readonly string _temp = Directory.CreateTempSubdirectory("game-tests-").FullName;
    private readonly CancellationToken _ct = CancellationToken.None;

    private ManagerPaths Paths => new(Path.Combine(_temp, "spt"), Path.Combine(_temp, "data"));

    public FikaGameTests()
    {
        var file = Path.Combine(Paths.UserMods, "fika-server", "assets", "configs", "fika.jsonc");
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        File.WriteAllText(file, """{ "server": { "apiKey": "right key" } }""");
    }

    public void Dispose() => Directory.Delete(_temp, true);

    private async Task<GameView?> ReadAsync(string raids, string players = Players)
    {
        using var fika = new FakeFika(path => path.Contains("/players ") ? players : path.Contains("/raids ") ? raids : Headless);
        using var game = new FikaGame(Paths, fika.Port);
        return await game.ReadAsync(_ct);
    }

    private static string Raid(string players, int status = 2, string host = "headless_1", string guid = "g1") =>
        $$"""[{"serverGuid":"{{guid}}","timestamp":5,"hostUsername":"{{host}}","status":{{status}},"players":[{{players}}],"isHeadless":true}]""";

    [Fact]
    public async Task A_raid_on_a_headless_client_does_not_count_its_host()
    {
        var view = await ReadAsync(Raid("\"h1\",\"p1\""));
        Assert.Equal(new GameRaid("g1 5", "headless_1", "h1", "Customs", 1), Assert.Single(view!.Raids));
        Assert.Equal(["Adam", "zoe"], view.Players.Select(player => player.Name));
        Assert.Equal("p2", view.Players[0].Id);
    }

    [Fact]
    public async Task A_scav_in_a_raid_is_counted_and_the_map_is_known_from_the_host()
    {
        // Fika lists a scav under an ID that is not the profile's.
        var view = await ReadAsync(Raid("\"scav-of-p1\"", host: "zoe"));
        Assert.Equal(new GameRaid("g1 5", "zoe", null, "Customs", 1), Assert.Single(view!.Raids));
    }

    [Fact]
    public async Task The_map_may_be_unknown() => Assert.Null((await ReadAsync(Raid("\"x\"", host: "nobody")))!.Raids.Single().Map);

    [Fact]
    public async Task A_player_in_the_hideout_does_not_make_it_a_map() => Assert.Null((await ReadAsync(
        Raid("\"p1\"", host: "zoe"), Players.Replace("\"level\":12,\"location\":3", "\"level\":12,\"location\":1")))!.Raids.Single().Map);

    [Fact]
    public async Task A_raid_that_still_loads_is_not_running() => Assert.Equal((0, true), await ReadAsync(Raid("\"h1\"", status: 0)) is { } view ? (view.Raids.Count, view.AnyRaid) : default);

    [Theory]
    [InlineData("not json")]
    [InlineData("{}")]
    [InlineData("""[{"players":5}]""")]
    public async Task What_cannot_be_read_is_not_known(string raids) => Assert.Null(await ReadAsync(raids));

    [Fact]
    public async Task A_message_goes_to_every_player_but_not_to_headless_clients()
    {
        var asked = new ConcurrentQueue<string>();
        using var fika = new FakeFika(path =>
        {
            asked.Enqueue(path);
            return path.Contains("/players ") ? Players : path.Contains("sendmessage") ? "" : Headless;
        });
        using var game = new FikaGame(Paths, fika.Port);
        Assert.Equal(2, await game.SayAsync("Restart in 10 minutes.", _ct));
        Assert.Equal(2, asked.Count(line => line.StartsWith("POST /fika/api/sendmessage ")));
    }

    [Fact]
    public async Task A_message_without_SPT_reaches_nobody()
    {
        using var game = new FikaGame(Paths, 1);
        Assert.Equal(0, await game.SayAsync("Hello", _ct));
    }

    [Fact]
    public void Its_questions_do_not_fill_the_log()
    {
        var log = new LogBuffer();
        log.Add("[Client Request] /fika/api/raids");
        log.Add("[Client Request] /fika/api/sendmessage");
        log.Add("[Client Request] /other");
        Assert.Equal(["[Client Request] /other"], log.Lines);
    }
}
