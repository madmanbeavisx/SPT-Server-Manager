using System.Net;
using System.Net.Sockets;
using Manager.Core;
using Manager.Core.Files;
using Manager.Core.Headless;

namespace Manager.Tests;

public sealed class FikaHeadlessTests : IDisposable
{
    private const string One = "6b37b5b5ee4db28cb827fef0", Two = "6b37b5b6ee4db28cb827fffa";

    private const string Full = """
        {
          // Who may ask
          "server": { "apiKey": "right key" },
          "headless": {
            "profiles": {
              "amount": 2, // kept
              "aliases": {}
            },
            "setLevelToAverageOfLobby": true,
            "restartAfterAmountOfRaids": 1,
          },
          /* the end */
        }
        """;

    private readonly string _temp = Directory.CreateTempSubdirectory("fika-headless-").FullName;
    private readonly ManagerPaths _paths;

    public FikaHeadlessTests()
    {
        _paths = new ManagerPaths(Path.Combine(_temp, "spt"), Path.Combine(_temp, "data"));
        Directory.CreateDirectory(Path.GetDirectoryName(Settings)!);
        Directory.CreateDirectory(_paths.Profiles);
        File.WriteAllText(Settings, Full);
    }

    public void Dispose() => Directory.Delete(_temp, true);

    private string Settings => Path.Combine(_paths.UserMods, "fika-server", "assets", "configs", "fika.jsonc");

    private void Profile(string id, string user) =>
        File.WriteAllText(Path.Combine(_paths.Profiles, id + ".json"), $$$"""{"info":{"id":"{{{id}}}","username":"{{{user}}}"},"characters":{}}""");

    private static string Clients(params (string Id, int State, int Players)[] clients) =>
        "{\"headlessClients\":[" + string.Join(',', clients.Select(c => $"{{\"profileId\":\"{c.Id}\",\"state\":{c.State},\"players\":{c.Players}}}")) + "]}";

    [Fact]
    public async Task Reads_who_is_connected()
    {
        using var fika = new FakeFika(_ => Clients((One, 0, 3), (Two, 1, 0)));
        using var headless = new FikaHeadless(_paths, fika.Port);
        var connected = await headless.ConnectedAsync(default);
        Assert.Equal(new Dictionary<string, int> { [One] = 3 }, connected);
        Assert.Equal(["Bearer right key"], fika.Keys);
    }

    [Theory]
    [InlineData("nonsense")]
    [InlineData("null")]
    [InlineData("""{"headlessClients":5}""")]
    [InlineData("""{"headlessClients":[{"profileId":5,"state":0,"players":0}]}""")]
    public async Task A_damaged_answer_means_not_known(string answer)
    {
        using var fika = new FakeFika(_ => answer);
        using var headless = new FikaHeadless(_paths, fika.Port);
        Assert.Null(await headless.ConnectedAsync(default));
    }

    [Fact]
    public async Task Takes_an_unused_profile_first()
    {
        Profile("6b2bdc6f3ba030005c8aaaab", "beavis");
        Profile(One, "headless_1");
        Profile(Two, "headless_2");
        File.WriteAllText(Path.Combine(_paths.Profiles, "broken.json"), "{");
        using var fika = new FakeFika(_ => Clients());
        using var headless = new FikaHeadless(_paths, fika.Port);
        Assert.Equal(Two, await headless.ProfileAsync(new HashSet<string> { One }, default));
    }

    [Theory]
    [InlineData("""{"id":"6b37b5b5ee4db28cb8270001"}""")]
    [InlineData("""{"Id":"6b37b5b5ee4db28cb8270001"}""")]
    [InlineData("\"6b37b5b5ee4db28cb8270001\"")]
    public async Task Asks_Fika_for_a_new_one_if_all_are_used(string answer)
    {
        Profile(One, "headless_1");
        Profile(Two, "headless_2"); // Used by a client that someone starts without the panel.
        var asked = new List<string>();
        using var fika = new FakeFika(line =>
        {
            lock (asked) asked.Add(line);
            return line.StartsWith("POST") ? answer : Clients((Two, 0, 0));
        });
        using var headless = new FikaHeadless(_paths, fika.Port);
        Assert.Equal("6b37b5b5ee4db28cb8270001", await headless.ProfileAsync(new HashSet<string> { One }, default));
        Assert.Contains("POST /fika/api/createheadlessprofile HTTP/1.1", asked);
        Assert.All(fika.Keys, key => Assert.Equal("Bearer right key", key));
    }

    [Theory]
    [InlineData("""{"id":"../../evil"}""")]
    [InlineData("{}")]
    public async Task A_strange_profile_is_not_taken(string answer)
    {
        using var fika = new FakeFika(line => line.StartsWith("POST") ? answer : Clients());
        using var headless = new FikaHeadless(_paths, fika.Port);
        await Assert.ThrowsAsync<HeadlessRefusedException>(() => headless.ProfileAsync(new HashSet<string>(), default));
    }

    [Fact]
    public async Task Needs_SPT_to_run()
    {
        int port;
        using (var fika = new FakeFika("", "")) port = fika.Port;
        using var headless = new FikaHeadless(_paths, port);
        Assert.Null(await headless.ConnectedAsync(default));
        var error = await Assert.ThrowsAsync<HeadlessRefusedException>(() => headless.ProfileAsync(new HashSet<string>(), default));
        Assert.Contains("SPT", error.Message);
    }

    [Fact]
    public void Writes_and_removes_names_and_keeps_the_rest()
    {
        using var headless = new FikaHeadless(_paths, 1);
        headless.Name(One, "Raid \"host\" ä");
        headless.Name(Two, "two");
        var text = File.ReadAllText(Settings);
        foreach (var kept in new[] { "// Who may ask", "\"amount\": 2, // kept", "/* the end */", "\"restartAfterAmountOfRaids\": 1," }) Assert.Contains(kept, text);
        Assert.Contains("ä", text);
        headless.Name(One, null);
        headless.Name(Two, null);
        headless.Name(Two, null);
        Assert.Equal(Full, File.ReadAllText(Settings));
    }

    [Fact]
    public void Wide_settings_round_trip()
    {
        using var headless = new FikaHeadless(_paths, 1);
        Assert.Equal(new FikaWide(1, true), headless.ReadWide());
        headless.WriteWide(new FikaWide(20, false));
        Assert.Equal(new FikaWide(20, false), headless.ReadWide());
        foreach (var raids in new[] { 0, 21 }) Assert.Throws<HeadlessRefusedException>(() => headless.WriteWide(new FikaWide(raids, false)));
        Assert.Contains("// kept", File.ReadAllText(Settings));
    }

    [Fact]
    public void Without_settings_that_is_said()
    {
        File.WriteAllText(Settings, "{ broken");
        using var headless = new FikaHeadless(_paths, 1);
        Assert.Null(headless.ReadWide());
        Assert.Throws<HeadlessRefusedException>(() => headless.Name(One, "x"));
        Assert.Equal("{ broken", File.ReadAllText(Settings));
    }

    [Theory]
    [InlineData("{}", """{"a":{"b":1}}""")]
    [InlineData("""{ "x": 1 }""", """{"a":{"b":1},"x":1}""")]
    [InlineData("""{ "a": 5 }""", """{"a":{"b":1}}""")]
    [InlineData("""{ "a": { /* b */ "b": [1, {"b": 2}] } }""", """{"a":{"b":1}}""")]
    [InlineData("""{ "b": 7, "a": { "c": "}", }, }""", """{"b":7,"a":{"b":1,"c":"}"}}""")]
    public void Sets_a_value_at_a_path(string text, string expected)
    {
        var lenient = new System.Text.Json.JsonDocumentOptions { CommentHandling = System.Text.Json.JsonCommentHandling.Skip, AllowTrailingCommas = true };
        var now = System.Text.Json.Nodes.JsonNode.Parse(JsonText.With(text, ["a", "b"], "1"), documentOptions: lenient);
        Assert.Equal(expected, now!.ToJsonString());
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("0.0.0.0")]
    [InlineData("127.0.0.1")]
    [InlineData("localhost")]
    public async Task This_computers_own_address_needs_no_check(string? address) =>
        Assert.Null(await new SptReach(1, TimeSpan.FromSeconds(5)).CheckAsync(address, default));

    [Fact]
    public async Task Says_when_SPTs_own_address_cannot_be_reached()
    {
        var reach = new SptReach(1, TimeSpan.FromMilliseconds(300));
        foreach (var address in new[] { "192.0.2.1", "no-such-host.invalid" }) // Both are never there.
        {
            var trouble = await reach.CheckAsync(address, default);
            Assert.Contains(address, trouble);
            Assert.Contains("router", trouble);
        }
    }

    [Fact]
    public async Task An_address_that_answers_is_fine()
    {
        var own = Dns.GetHostAddresses(Dns.GetHostName()).FirstOrDefault(a => a.AddressFamily == AddressFamily.InterNetwork);
        if (own is null) return; // Without a network there is nothing to check.
        using var listener = new TcpListener(IPAddress.Any, 0);
        listener.Start();
        Assert.Null(await new SptReach(((IPEndPoint)listener.LocalEndpoint).Port, TimeSpan.FromSeconds(5)).CheckAsync(own.ToString(), default));
    }
}
