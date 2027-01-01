using Manager.Core;
using Manager.Core.Server;

namespace Manager.Tests;

public sealed class OnlinePlayersTests : IDisposable
{
    private const string NoHeadless = """{"headlessClients":[]}""";
    private readonly string _temp = Directory.CreateTempSubdirectory("players-tests-").FullName;
    private readonly CancellationToken _ct = CancellationToken.None;

    private ManagerPaths Paths => new(Path.Combine(_temp, "spt"), Path.Combine(_temp, "data"));
    private string Settings => Path.Combine(Paths.UserMods, "fika-server", "assets", "configs", "fika.jsonc");

    public void Dispose() => Directory.Delete(_temp, true);

    private void WriteSettings(string text = """{ "server": { "apiKey": "right key", /* a note */ }, }""")
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Settings)!);
        File.WriteAllText(Settings, text);
    }

    private async Task<IReadOnlyList<OnlinePlayer>?> AskAsync(FakeFika fika)
    {
        using var players = new FikaPlayers(Paths, fika.Port);
        return await players.ReadAsync(_ct);
    }

    [Fact]
    public async Task Players_are_listed_by_name_without_headless_clients()
    {
        WriteSettings();
        using var fika = new FakeFika(
            """
            {"players":[{"profileId":"1","nickname":"zoe","level":12,"location":8},{"profileId":"2","nickname":"Adam","level":3,"location":0},
            {"profileId":"3","nickname":"headless","level":1,"location":3},{"profileId":"4","nickname":"Ben","level":9,"location":99}]}
            """,
            """{"headlessClients":[{"profileId":"3"}]}""");

        Assert.Equal([new("Adam", 3, null), new("Ben", 9, null), new("zoe", 12, "Streets of Tarkov")], await AskAsync(fika));
        Assert.Equal(["Bearer right key", "Bearer right key"], fika.Keys);
    }

    [Fact]
    public async Task Nobody_is_not_the_same_as_not_known()
    {
        using var fika = new FakeFika("""{"players":[]}""", NoHeadless);
        Assert.Null(await AskAsync(fika));
        Assert.Empty(fika.Keys);
        WriteSettings();
        Assert.Equal([], await AskAsync(fika));
    }

    [Theory]
    [InlineData("not json")]
    [InlineData("[]")]
    [InlineData("""{ "server": 5 }""")]
    [InlineData("""{ "server": { "apiKey": 5 } }""")]
    [InlineData("""{ "server": { "apiKey": "" } }""")]
    [InlineData("""{ "server": { "apiKey": "a\nb: c" } }""")]
    public async Task Settings_without_a_usable_key_ask_nothing(string settings)
    {
        WriteSettings(settings);
        using var fika = new FakeFika("""{"players":[]}""", NoHeadless);
        Assert.Null(await AskAsync(fika));
        Assert.Empty(fika.Keys);
    }

    [Theory]
    [InlineData("nonsense")]
    [InlineData("null")]
    [InlineData("""{"players":null}""")]
    [InlineData("""{"players":{}}""")]
    [InlineData("""{"players":[5]}""")]
    [InlineData("""{"players":[{"level":"high"}]}""")]
    [InlineData("""{"players":[{"level":1,"level":2}]}""")]
    public async Task Damaged_answers_mean_not_known(string answer)
    {
        WriteSettings();
        using var fika = new FakeFika(answer, NoHeadless);
        Assert.Null(await AskAsync(fika));
    }

    [Fact]
    public async Task Refusals_and_huge_answers_mean_not_known()
    {
        WriteSettings();
        using (var refusing = new FakeFika("""{"players":[]}""", NoHeadless, "403 Forbidden")) Assert.Null(await AskAsync(refusing));
        using var huge = new FakeFika("""{"players":[]}""" + new string(' ', 2 * 1024 * 1024), NoHeadless);
        Assert.Null(await AskAsync(huge));
    }

    [Fact]
    public async Task Nothing_listens_means_not_known()
    {
        WriteSettings();
        int port;
        using (var fika = new FakeFika("", "")) port = fika.Port;
        using var players = new FikaPlayers(Paths, port);
        Assert.Null(await players.ReadAsync(_ct));
    }
}
