using System.Net;
using System.Net.Http.Headers;
using System.Threading.Channels;
using Manager.Core.Archives;
using Manager.Core.Forge;

namespace Manager.Tests;

public sealed class ForgeClientTests : IDisposable
{
    private readonly string _temp = Directory.CreateTempSubdirectory("forge-tests-").FullName;
    private readonly FakeForge _forge = new();
    private readonly FakeTime _time = new();
    private readonly CancellationToken _ct = CancellationToken.None;

    public void Dispose() => Directory.Delete(_temp, true);

    private ForgeClient Client(long maxBytes = ModArchive.MaxBytes) => new(_forge, _time, _temp, maxBytes);

    private static ForgeVersion Version(int id = 7, string link = "https://sp-mod.com/mod/download/1/x/1.0.0") =>
        new(id, "1.0.0", link, 3, "unknown");

    private static HttpResponseMessage Json(string body, HttpStatusCode status = HttpStatusCode.OK) =>
        new(status) { Content = new StringContent(body) };

    private static HttpResponseMessage Fixture(string name) =>
        Json(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Fixtures", name)));

    private static HttpResponseMessage Bytes(string text) => new() { Content = new ByteArrayContent(System.Text.Encoding.ASCII.GetBytes(text)) };

    private static HttpResponseMessage TooMany(TimeSpan? retryAfter = null)
    {
        var response = new HttpResponseMessage(HttpStatusCode.TooManyRequests);
        if (retryAfter is { } delta) response.Headers.RetryAfter = new RetryConditionHeaderValue(delta);
        return response;
    }

    private static HttpResponseMessage Redirect(string location)
    {
        var response = new HttpResponseMessage(HttpStatusCode.Found);
        response.Headers.Location = new Uri(location, UriKind.RelativeOrAbsolute);
        return response;
    }

    [Fact]
    public async Task Search_sends_spt_version_and_generic_user_agent()
    {
        _forge.Reply = _ => Fixture("forge-search.json");

        var mods = await Client().SearchAsync("free cam&x", "5.0.0", _ct);

        var request = Assert.Single(_forge.Requests);
        Assert.StartsWith("https://sp-mod.com/api/v0/mods?", request.Url);
        Assert.Contains("query=free%20cam%26x", request.Url);
        Assert.Contains("filter[spt_version]=5.0.0", request.Url);
        Assert.Contains("include=versions", request.Url);
        Assert.Contains("per_page=20", request.Url);
        Assert.Equal("spt-server-manager/1.0", request.UserAgent);
        var mod = Assert.Single(mods);
        Assert.Equal((164, "com.terkoiz.freecam", "Freecam", "https://sp-mod.com/mod/164/freecam"), (mod.Id, mod.Guid, mod.Name, mod.Url));
    }

    [Fact]
    public async Task Search_is_cached_for_two_hours()
    {
        _forge.Reply = _ => Fixture("forge-search.json");
        var client = Client();

        await client.SearchAsync("a", "5.0.0", _ct);
        _time.Advance(TimeSpan.FromMinutes(119));
        await client.SearchAsync("a", "5.0.0", _ct);
        Assert.Single(_forge.Requests);

        _time.Advance(TimeSpan.FromMinutes(1));
        await client.SearchAsync("a", "5.0.0", _ct);
        Assert.Equal(2, _forge.Requests.Count);
    }

    [Fact]
    public async Task Version_matches_the_spt_version()
    {
        _forge.Reply = _ => Fixture("forge-search.json");

        var mods = await Client().SearchAsync("freecam", "5.0.0", _ct);

        var version = mods[0].Version!;
        Assert.Equal((17794, "1.4.9", 7142L, "unknown"), (version.Id, version.Version, version.Size, version.FikaCompatibility));
        Assert.Equal("https://sp-mod.com/mod/download/164/freecam/1.4.9/33016", version.Link);
    }

    [Theory]
    [InlineData("1.10.0", "1.9.0", "1.10.0", "1.2.0")]
    [InlineData("1.10.0", "1.10.0-beta.1", "1.10.0", "1.10.0-beta.2")]
    [InlineData("1.10.0-beta.10", "1.10.0-beta.2", "1.10.0-beta.10", "1.9.0")]
    public async Task The_newest_of_several_matching_versions_is_picked(string newest, params string[] listed)
    {
        // 2.0.0 is newer than all of them, but is for another SPT version.
        var versions = "[" + string.Join(',', listed.Select((v, i) => VersionJson(i + 1, v, "~5.0.0"))
            .Append(VersionJson(99, "2.0.0", "~4.1"))) + "]";
        _forge.Reply = r => Json(r.RequestUri!.AbsolutePath switch
        {
            "/api/v0/mods" => $$"""{"success":true,"data":[{"id":1,"name":"Mod","versions":{{versions}}}]}""",
            "/api/v0/mod/1" => """{"success":true,"data":{"id":1,"name":"Mod"}}""",
            _ => $$"""{"success":true,"data":{{versions}}}""",
        });
        var client = Client();

        var found = Assert.Single(await client.SearchAsync("mod", "5.0.0", _ct));
        var read = await client.GetModAsync(1, "5.0.0", null, _ct);

        Assert.Equal(newest, found.Version!.Version);
        Assert.Equal(newest, read.Version!.Version);
    }

    private static string VersionJson(int id, string version, string constraint) =>
        $$"""{"id":{{id}},"version":"{{version}}","link":"https://sp-mod.com/x","spt_version_constraint":"{{constraint}}"}""";

    [Fact]
    public async Task A_null_entry_in_the_versions_list_is_reported_and_not_cached()
    {
        _forge.Reply = r => r.RequestUri!.AbsolutePath.EndsWith("/versions")
            ? Json("""{"success":true,"data":[null]}""")
            : Fixture("forge-mod.json");
        var client = Client();

        await Assert.ThrowsAsync<ForgeUnavailableException>(() => client.GetModAsync(164, "5.0.0", null, _ct));
        _forge.Reply = _ => Fixture("forge-versions.json");

        Assert.Equal("1.4.9", (await client.GetModAsync(164, "5.0.0", null, _ct)).Version!.Version);
    }

    [Fact]
    public async Task A_null_entry_in_the_file_list_is_reported_and_not_cached()
    {
        _forge.Reply = _ => Json("""{"success":true,"data":{"files":["a.dll",null]}}""");
        var client = Client();

        await Assert.ThrowsAsync<ForgeUnavailableException>(() => client.GetFilesAsync(1, 2, _ct));
        await Assert.ThrowsAsync<ForgeUnavailableException>(() => client.GetFilesAsync(1, 2, _ct));

        Assert.Equal(2, _forge.Requests.Count);
    }

    [Theory]
    [InlineData(" ~5.0.0", "5.0.0", true)]
    [InlineData(" ~5.0.0", "5.0.7", true)]
    [InlineData("~5.0.0", "5.1.0", false)]
    [InlineData("~4.1", "4.1.6", true)]
    [InlineData("~4.1", "4.2.0", true)]
    [InlineData("~4.1", "5.0.0", false)]
    [InlineData("~4.0 <4.1.0", "4.0.13", true)]
    [InlineData("~4.0 <4.1.0", "4.1.0", false)]
    [InlineData("5.0.0", "5.0.0", true)]
    [InlineData("4.0.13", "4.0.1", false)]
    [InlineData("^3.8.0", "3.11.4", true)]
    [InlineData("^3.8.0", "4.0.0", false)]
    [InlineData(">= 5.0.0, < 6", "5.2.0", true)]
    [InlineData("~3.11.0 || ~5.0.0", "5.0.0", true)]
    [InlineData("5.0.*", "5.0.4", true)]
    [InlineData("5.0.*", "5.1.0", false)]
    [InlineData("", "5.0.0", false)]
    [InlineData(null, "5.0.0", false)]
    [InlineData("latest", "5.0.0", false)]
    [InlineData("~5.0.0 || soon", "5.0.0", false)]
    [InlineData(">=", "5.0.0", false)]
    public void Constraints_follow_the_forge_rules(string? constraint, string spt, bool matches) =>
        Assert.Equal(matches, SptConstraint.Accepts(constraint, spt));

    [Fact]
    public async Task A_mod_is_read_with_its_newest_matching_version_and_cached_for_two_hours()
    {
        _forge.Reply = r => Fixture(r.RequestUri!.AbsolutePath.EndsWith("/versions") ? "forge-versions.json" : "forge-mod.json");
        var client = Client();

        var mod = await client.GetModAsync(164, "5.0.0", null, _ct);
        _time.Advance(TimeSpan.FromMinutes(119));
        var missing = await client.GetModAsync(164, "5.0.0", "1.4.8", _ct);

        Assert.Equal("1.4.9", mod.Version!.Version);
        Assert.Null(missing.Version);
        Assert.Equal("Freecam", missing.Name);
        Assert.Equal(2, _forge.Requests.Count);
        Assert.Contains(_forge.Requests, r => r.Url.StartsWith("https://sp-mod.com/api/v0/mod/164/versions?filter[spt_version]=5.0.0"));

        _time.Advance(TimeSpan.FromMinutes(1));
        await client.GetModAsync(164, "5.0.0", null, _ct);
        Assert.Equal(4, _forge.Requests.Count);
    }

    [Fact]
    public async Task Files_are_listed_and_a_missing_list_is_empty()
    {
        _forge.Reply = r => r.RequestUri!.AbsolutePath.EndsWith("/17794/file-tree")
            ? Fixture("forge-file-tree.json")
            : Json("""{"success":false,"code":"NOT_FOUND"}""", HttpStatusCode.NotFound);

        Assert.Equal(["BepInEx/plugins/Terkoiz.Freecam/Terkoiz.Freecam.dll"], await Client().GetFilesAsync(164, 17794, _ct));
        var client = Client();
        Assert.Empty(await client.GetFilesAsync(164, 1, _ct));
        Assert.Empty(await client.GetFilesAsync(164, 1, _ct));
        Assert.Equal(2, _forge.Requests.Count);
        Assert.Equal("https://sp-mod.com/api/v0/mod/164/versions/17794/file-tree", _forge.Requests[0].Url);
    }

    [Theory]
    [InlineData("""[{"version":"4.1.7","version_labels":""},{"version":"5.0.10","version_labels":"","link":"https://x.test/"},{"version":"5.0.9"},{"version":"5.1.0","version_labels":"rc1"}]""", "5.0.10")]
    [InlineData("[]", null)]
    public async Task The_newest_released_SPT_is_found(string data, string? expected)
    {
        _forge.Reply = _ => Json($$"""{"success":true,"data":{{data}}}""");
        Assert.Equal(expected, (await Client().GetNewestSptAsync(_ct))?.Version);
    }

    [Fact]
    public async Task Dependencies_and_updates_are_parsed()
    {
        _forge.Reply = r => Fixture(r.RequestUri!.AbsolutePath.EndsWith("/updates") ? "forge-updates.json" : "forge-dependencies.json");
        var client = Client();

        var dependencies = await client.GetDependenciesAsync(2357, "3.0.0", "5.0.0", _ct);

        Assert.Equal(2, dependencies.Count);
        var library = dependencies[0];
        Assert.Equal((5, "Library", "2.1.0", false), (library.ModId, library.Name, library.Version!.Version, library.Conflict));
        var core = Assert.Single(library.Children);
        Assert.True(core.Conflict);
        Assert.Null(dependencies[1].Version);
        Assert.Empty(dependencies[1].Children);
        Assert.Contains("mods=2357%3A3.0.0&spt_version=5.0.0", _forge.Requests[0].Url);

        var report = await client.GetUpdatesAsync(new Dictionary<int, string> { [164] = "1.4.8", [20] = "2.0.0" }, "5.0.0", _ct);

        Assert.Equal("1.4.9", Assert.Single(report.Updates, u => u.Key == 164).Value.Version);
        Assert.Equal("Dependent Mod needs version ^2.0.0.", report.Blocked[20]);
        Assert.Equal([30], report.Incompatible);
        Assert.Contains("/mods/updates?mods=20%3A2.0.0%2C164%3A1.4.8&spt_version=5.0.0", _forge.Requests[1].Url);
    }

    [Fact]
    public async Task Needs_of_several_mods_take_one_request()
    {
        _forge.Reply = _ => Json("""{"success":true,"data":{"1:1.0.0":[{"id":5,"name":"Library","conflict":false,"dependencies":[]}],"2:2.0":[]}}""");
        var needs = await Client().GetDependenciesAsync(new Dictionary<int, string> { [2] = "2.0", [1] = "1.0.0", [3] = "9" }, "5.0.0", _ct);

        Assert.Equal([1, 2], needs.Keys.Order());
        Assert.Equal("Library", Assert.Single(needs[1]).Name);
        Assert.Contains("mods=1%3A1.0.0%2C2%3A2.0%2C3%3A9&spt_version=5.0.0", Assert.Single(_forge.Requests).Url);
    }

    [Fact]
    public async Task Accepted_versions_are_those_of_the_asked_release()
    {
        _forge.Reply = _ => Json("""{"success":true,"data":[{"version":"2.0.0","dependencies":[{"id":902,"versions":[{"version":"2.0.0"},{"version":"1.9.0"}]}]}]}""");
        var accepted = await Client().GetAcceptedAsync(918, "2.0.0", _ct);

        Assert.Equal(["2.0.0", "1.9.0"], accepted[902]);
        Assert.Contains("/mod/918/versions?include=dependencies&filter%5Bversion%5D=2.0.0", Assert.Single(_forge.Requests).Url);
    }

    [Fact]
    public async Task Release_notes_come_with_their_versions()
    {
        _forge.Reply = _ => Json("""{"success":true,"data":[{"id":2,"version":"1.1.0","description":"<p>New</p>"},{"id":1,"version":"1.0.0","description":null}]}""");

        Assert.Equal([new("1.1.0", "<p>New</p>"), new("1.0.0", "")], await Client().GetNotesAsync(5, _ct));
        Assert.Contains("/mod/5/versions?per_page=20&sort=-version", Assert.Single(_forge.Requests).Url);
    }

    [Fact]
    public async Task No_installed_mods_makes_no_request()
    {
        var report = await Client().GetUpdatesAsync(new Dictionary<int, string>(), "5.0.0", _ct);

        Assert.Empty(report.Updates);
        Assert.Empty(report.Blocked);
        Assert.Empty(report.Incompatible);
        Assert.Empty(_forge.Requests);
    }

    [Theory]
    [InlineData(HttpStatusCode.InternalServerError, """{"success":true,"data":[]}""")]
    [InlineData(HttpStatusCode.OK, """{"success":false,"data":[]}""")]
    [InlineData(HttpStatusCode.OK, "<html>")]
    [InlineData(HttpStatusCode.OK, """{"success":true}""")]
    [InlineData(HttpStatusCode.OK, """{"success":true,"data":[{"id":1}]}""")]
    [InlineData(HttpStatusCode.OK, """{"success":true,"data":[null]}""")]
    public async Task Bad_answers_are_reported_and_not_cached(HttpStatusCode status, string body)
    {
        _forge.Reply = _ => Json(body, status);
        var client = Client();

        await Assert.ThrowsAsync<ForgeUnavailableException>(() => client.SearchAsync("a", "5.0.0", _ct));
        await Assert.ThrowsAsync<ForgeUnavailableException>(() => client.SearchAsync("a", "5.0.0", _ct));

        Assert.Equal(2, _forge.Requests.Count);
    }

    [Fact]
    public async Task Network_failure_is_reported()
    {
        _forge.Reply = _ => throw new HttpRequestException("no route");

        var search = await Assert.ThrowsAsync<ForgeUnavailableException>(() => Client().SearchAsync("a", "5.0.0", _ct));
        var download = await Assert.ThrowsAsync<ForgeUnavailableException>(() => Client().DownloadAsync(1, Version(), _ct));

        Assert.Equal("The Forge can't be reached.", search.Message);
        Assert.Equal("The Forge can't be reached.", download.Message);
    }

    [Fact]
    public async Task Cancellation_stays_a_cancellation()
    {
        using var cancel = new CancellationTokenSource();
        cancel.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Client().SearchAsync("a", "5.0.0", cancel.Token));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Client().DownloadAsync(1, Version(), cancel.Token));
    }

    [Fact]
    public async Task Download_from_another_site_waits_on_429()
    {
        const string elsewhere = "https://github.com/a/b.zip";
        var replies = new Queue<HttpResponseMessage>([TooMany(TimeSpan.FromSeconds(2)), Bytes("abc")]);
        _forge.Reply = _ => replies.Dequeue();

        var download = Client().DownloadAsync(1, Version(link: elsewhere), _ct);
        await _time.TimerStarted();
        _time.Advance(TimeSpan.FromSeconds(1.9));
        Assert.False(download.IsCompleted);
        Assert.Single(_forge.Requests);
        _time.Advance(TimeSpan.FromSeconds(0.1));

        Assert.Equal("abc", await File.ReadAllTextAsync(await download));

        _forge.Reply = _ => TooMany();
        _forge.Requests.Clear();
        var failing = Client().DownloadAsync(2, Version(link: elsewhere), _ct);
        foreach (var seconds in new[] { 5, 10, 20, 40 })
        {
            Assert.Equal(TimeSpan.FromSeconds(seconds), await _time.TimerStarted());
            _time.Advance(TimeSpan.FromSeconds(seconds));
        }

        await Assert.ThrowsAsync<ForgeUnavailableException>(() => failing);
        Assert.Equal(5, _forge.Requests.Count);
    }

    [Theory]
    [InlineData(HttpStatusCode.TooManyRequests, 1)]
    [InlineData(HttpStatusCode.Forbidden, 24)]
    public async Task Nothing_is_asked_while_the_Forge_blocks_this_address(HttpStatusCode status, int hours)
    {
        var client = Client();
        _forge.Reply = _ => Fixture("forge-search.json");
        await client.SearchAsync("kept", "5.0.0", _ct);
        _forge.Reply = _ => Json("", status);
        await Assert.ThrowsAsync<ForgeUnavailableException>(() => client.SearchAsync("a", "5.0.0", _ct));
        Assert.Equal(2, _forge.Requests.Count);

        _forge.Reply = _ => Fixture("forge-search.json");
        Assert.Single(await client.SearchAsync("kept", "5.0.0", _ct));
        _time.Advance(TimeSpan.FromHours(hours) - TimeSpan.FromMinutes(5));
        var refused = await Assert.ThrowsAsync<ForgeUnavailableException>(() => client.SearchAsync("b", "5.0.0", _ct));
        Assert.Contains("in 5 minutes", refused.Message);
        await Assert.ThrowsAsync<ForgeUnavailableException>(() => client.DownloadAsync(1, Version(), _ct));
        Assert.Equal(2, _forge.Requests.Count);

        _time.Advance(TimeSpan.FromMinutes(5));
        Assert.Single(await client.SearchAsync("b", "5.0.0", _ct));
    }

    [Fact]
    public async Task A_longer_wait_that_the_Forge_asks_for_is_kept()
    {
        var client = Client();
        _forge.Reply = _ => TooMany(TimeSpan.FromHours(3));
        await Assert.ThrowsAsync<ForgeUnavailableException>(() => client.SearchAsync("a", "5.0.0", _ct));

        _time.Advance(TimeSpan.FromHours(2));
        var refused = await Assert.ThrowsAsync<ForgeUnavailableException>(() => client.SearchAsync("a", "5.0.0", _ct));

        Assert.Contains("in 1 hour", refused.Message);
        Assert.Single(_forge.Requests);
    }

    [Fact]
    public async Task A_refused_download_does_not_count_as_a_ban()
    {
        var client = Client();
        _forge.Reply = _ => Json("", HttpStatusCode.Forbidden);
        await Assert.ThrowsAsync<ForgeUnavailableException>(() => client.DownloadAsync(1, Version(), _ct));

        _forge.Reply = _ => Fixture("forge-search.json");
        Assert.Single(await client.SearchAsync("a", "5.0.0", _ct));
    }

    [Fact]
    public async Task File_lists_stop_at_60_requests_a_minute_and_the_rest_waits_at_90()
    {
        var client = Client();
        _forge.Reply = r => r.RequestUri!.AbsolutePath.EndsWith("/file-tree") ? Fixture("forge-file-tree.json") : Fixture("forge-search.json");
        for (var i = 0; i < 60; i++) await client.GetFilesAsync(1, i, _ct);

        await Assert.ThrowsAsync<ForgeUnavailableException>(() => client.GetFilesAsync(1, 60, _ct));
        Assert.Equal(60, _forge.Requests.Count);
        for (var i = 0; i < 30; i++) await client.SearchAsync("a" + i, "5.0.0", _ct);
        Assert.Equal(90, _forge.Requests.Count);

        var waiting = client.SearchAsync("late", "5.0.0", _ct);
        Assert.Equal(TimeSpan.FromMinutes(1), await _time.TimerStarted());
        Assert.False(waiting.IsCompleted);
        Assert.Equal(90, _forge.Requests.Count);
        _time.Advance(TimeSpan.FromMinutes(1));

        Assert.Single(await waiting);
        await client.GetFilesAsync(1, 60, _ct);
        Assert.Equal(92, _forge.Requests.Count);
    }

    [Fact]
    public async Task Answers_older_than_a_minute_are_asked_for_again_after_a_refresh()
    {
        var client = Client();
        _forge.Reply = _ => Fixture("forge-search.json");
        await client.SearchAsync("a", "5.0.0", _ct);

        _time.Advance(TimeSpan.FromSeconds(59));
        client.Refresh();
        await client.SearchAsync("a", "5.0.0", _ct);
        Assert.Single(_forge.Requests);

        _time.Advance(TimeSpan.FromSeconds(1));
        client.Refresh();
        await client.SearchAsync("a", "5.0.0", _ct);
        Assert.Equal(2, _forge.Requests.Count);
    }

    [Fact]
    public async Task Updates_are_kept_for_half_an_hour()
    {
        var client = Client();
        _forge.Reply = _ => Fixture("forge-updates.json");
        var installed = new Dictionary<int, string> { [164] = "1.4.8" };
        await client.GetUpdatesAsync(installed, "5.0.0", _ct);

        _time.Advance(TimeSpan.FromMinutes(29));
        await client.GetUpdatesAsync(installed, "5.0.0", _ct);
        Assert.Single(_forge.Requests);

        _time.Advance(TimeSpan.FromMinutes(1));
        await client.GetUpdatesAsync(installed, "5.0.0", _ct);
        Assert.Equal(2, _forge.Requests.Count);
    }

    [Fact]
    public async Task Downloads_run_one_at_a_time()
    {
        var first = new TaskCompletionSource<HttpResponseMessage>();
        _forge.ReplyAsync = _ => _forge.Requests.Count == 1 ? first.Task : Task.FromResult(Bytes("two"));
        var client = Client();

        var one = client.DownloadAsync(1, Version(1), _ct);
        var two = client.DownloadAsync(2, Version(2), _ct);
        Assert.Single(_forge.Requests);
        first.SetResult(Bytes("one"));

        Assert.Equal(Path.Combine(_temp, "1-1"), await one);
        Assert.Equal(Path.Combine(_temp, "2-2"), await two);
        Assert.Equal(2, _forge.Requests.Count);
    }

    [Fact]
    public async Task Finished_download_is_reused()
    {
        _forge.Reply = _ => Bytes("abc");

        var file = await Client().DownloadAsync(1, Version(), _ct);
        Assert.Equal(file, await Client().DownloadAsync(1, Version(), _ct));

        Assert.Single(_forge.Requests);
        Assert.Equal(Path.Combine(_temp, "1-7"), file);
        Assert.Equal([file], Directory.GetFiles(_temp));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_cut_off_download_leaves_no_file(bool throws)
    {
        _forge.Reply = _ =>
        {
            var content = new StreamContent(new CutOffStream(throws));
            content.Headers.ContentLength = 100;
            return new HttpResponseMessage { Content = content };
        };

        await Assert.ThrowsAsync<ForgeUnavailableException>(() => Client().DownloadAsync(1, Version(), _ct));

        Assert.Empty(Directory.GetFiles(_temp));
    }

    [Fact]
    public async Task Too_large_downloads_are_refused()
    {
        _forge.Reply = _ => Bytes("abcd");
        Assert.True(File.Exists(await Client(maxBytes: 4).DownloadAsync(1, Version(), _ct)));

        // Announced too large.
        await Assert.ThrowsAsync<ModRefusedException>(() => Client(maxBytes: 3).DownloadAsync(2, Version(), _ct));

        // Nothing announced.
        _forge.Reply = _ => new HttpResponseMessage { Content = new StreamContent(new CutOffStream(false, 4)) };
        await Assert.ThrowsAsync<ModRefusedException>(() => Client(maxBytes: 3).DownloadAsync(3, Version(), _ct));

        Assert.Single(Directory.GetFiles(_temp));
    }

    [Fact]
    public async Task Redirects_are_followed_only_over_https()
    {
        _forge.Reply = r => r.RequestUri!.Host == "github.com" ? Bytes("abc") : Redirect("https://github.com/a/b.zip");
        await Client().DownloadAsync(1, Version(), _ct);
        Assert.Equal("https://github.com/a/b.zip", _forge.Requests[1].Url);
        Assert.Equal("spt-server-manager/1.0", _forge.Requests[1].UserAgent);

        _forge.Requests.Clear();
        _forge.Reply = _ => Redirect("http://github.com/a/b.zip");
        await Assert.ThrowsAsync<ForgeUnavailableException>(() => Client().DownloadAsync(2, Version(), _ct));
        await Assert.ThrowsAsync<ForgeUnavailableException>(
            () => Client().DownloadAsync(3, Version(link: "http://sp-mod.com/x"), _ct));
        Assert.Single(_forge.Requests);

        _forge.Reply = _ => Redirect("/again");
        await Assert.ThrowsAsync<ForgeUnavailableException>(() => Client().DownloadAsync(4, Version(), _ct));
    }

    private sealed class FakeForge : HttpMessageHandler
    {
        public List<(string Url, string UserAgent)> Requests { get; } = [];
        public Func<HttpRequestMessage, HttpResponseMessage> Reply { set => ReplyAsync = r => Task.FromResult(value(r)); }
        public Func<HttpRequestMessage, Task<HttpResponseMessage>> ReplyAsync { get; set; } =
            _ => throw new InvalidOperationException("No request was expected.");

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Requests.Add((request.RequestUri!.AbsoluteUri, request.Headers.UserAgent.ToString()));
            return ReplyAsync(request);
        }
    }

    /// <summary>A clock that only moves when told to.</summary>
    private sealed class FakeTime : TimeProvider
    {
        private readonly List<Timer> _timers = [];
        private readonly Channel<TimeSpan> _started = Channel.CreateUnbounded<TimeSpan>();
        private DateTimeOffset _now = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);

        public override DateTimeOffset GetUtcNow() => _now;

        /// <summary>Waits for the next timer and returns how long it is for.</summary>
        public Task<TimeSpan> TimerStarted() => _started.Reader.ReadAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(10));

        public void Advance(TimeSpan by)
        {
            _now += by;
            foreach (var timer in _timers.Where(t => t.Due <= _now).ToList())
            {
                _timers.Remove(timer);
                timer.Fire();
            }
        }

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            var timer = new Timer(_now + dueTime, () => callback(state));
            _timers.Add(timer);
            _started.Writer.TryWrite(dueTime);
            return timer;
        }

        private sealed class Timer(DateTimeOffset due, Action fire) : ITimer
        {
            public DateTimeOffset Due => due;
            public void Fire() => fire();
            public bool Change(TimeSpan dueTime, TimeSpan period) => true;
            public void Dispose() { }
            public ValueTask DisposeAsync() => ValueTask.CompletedTask;
        }
    }

    /// <summary>Gives some bytes, then ends or breaks.</summary>
    private sealed class CutOffStream(bool throws, int length = 10) : MemoryStream(new byte[length])
    {
        public override bool CanSeek => false;

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) =>
            throws && Position == Length
                ? ValueTask.FromException<int>(new IOException("connection reset"))
                : base.ReadAsync(buffer, cancellationToken);
    }
}
