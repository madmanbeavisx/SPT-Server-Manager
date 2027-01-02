using System.Net;
using System.Security.Cryptography;
using System.Text.Json;
using Manager.Core;
using Manager.Core.Archives;
using Manager.Core.GitHub;
using Manager.Core.Mods;

namespace Manager.Tests;

/// <summary>Links to GitHub, its releases and their files. Nothing here asks the real GitHub.</summary>
public sealed partial class GitHubTests : IDisposable
{
    private readonly string _temp = Directory.CreateTempSubdirectory("github-tests-").FullName;
    private readonly FakeTime _time = new();
    private readonly FakeSite _site = new();
    private readonly ManagerPaths _paths;
    private readonly GitHubClient _github;

    public GitHubTests()
    {
        _paths = new ManagerPaths(Path.Combine(_temp, "spt"), Path.Combine(_temp, "data"));
        _github = new GitHubClient(_site, _time, new UploadFolder(_paths, _ => { }));
    }

    public void Dispose() => Directory.Delete(_temp, true);

    private string[] Kept => Directory.Exists(_paths.Uploads) ? Directory.GetFiles(_paths.Uploads) : [];

    // ---- Links ----

    [Theory]
    [InlineData("https://github.com/a/b", null, null)]
    [InlineData("  github.com/a/b.git ", null, null)]
    [InlineData("http://www.github.com/a/b/", null, null)]
    [InlineData("https://GitHub.com/a/b?tab=readme#top", null, null)]
    [InlineData("https://github.com/a/b/releases", null, null)]
    [InlineData("https://github.com/a/b/releases/latest", null, null)]
    [InlineData("https://github.com/a/b/tree/main", null, null)]
    [InlineData("https://github.com/a/b/releases/tag/v1.0", "v1.0", null)]
    [InlineData("https://github.com/a/b/releases/tag/release%2F1.0", "release/1.0", null)]
    [InlineData("https://github.com/a/b/releases/tag/release/1.0%2Bspt5", "release/1.0+spt5", null)]
    [InlineData("https://github.com/a/b/releases/download/release/1.0/My%20Mod.zip", "release/1.0", "My Mod.zip")]
    [InlineData("https://github.com/a/b/releases/latest/download/Mod.7z", null, "Mod.7z")]
    public void Links_are_understood(string text, string? tag, string? file) =>
        Assert.Equal(new GitHubLink("a", "b", tag, file), GitHubLink.Parse(text));

    [Theory]
    [InlineData(null)]
    [InlineData(" ")]
    [InlineData("a mod")]
    [InlineData("https://github.com/a")]
    [InlineData("https://github.com/a/..")]
    [InlineData("https://github.com/a/%2e%2e")]
    [InlineData("https://github.com/a/b%2Fc")]
    [InlineData("https://github.com/a/b/releases/tag/x%2F..")]
    [InlineData("https://github.com.evil.test/a/b")]
    [InlineData("https://evil.test/github.com/a/b")]
    [InlineData("https://github.com@evil.test/a/b")]
    [InlineData("https://github.com:444/a/b")]
    [InlineData("ftp://github.com/a/b")]
    public void Other_links_are_refused(string? text) =>
        Assert.Contains("link to a mod on GitHub", Assert.Throws<ModRefusedException>(() => GitHubLink.Parse(text)).Message);

    [Fact]
    public void Source_code_and_other_files_are_refused_with_the_reason()
    {
        Assert.Contains("Source code", Refusal("https://github.com/a/b/archive/refs/tags/v1.zip"));
        Assert.Contains("zip or 7z", Refusal("https://github.com/a/b/releases/download/v1/Mod.rar"));

        static string Refusal(string link) => Assert.Throws<ModRefusedException>(() => GitHubLink.Parse(link)).Message;
    }

    [Theory]
    [InlineData("v1.0", "1.0")]
    [InlineData("1.0", "1.0")]
    [InlineData("version-1", "version-1")]
    public void The_version_is_the_tag_without_its_v(string tag, string version) =>
        Assert.Equal(version, new GitHubSource("a", "b", tag, "Mod.zip").Version);

    // ---- Releases ----

    [Fact]
    public async Task The_newest_release_lists_only_archives()
    {
        _site.Release("latest", "v1.0", ("Mod.zip", "abc", true), ("Mod.7Z", "de", true), ("Mod.dll", "x", true), ("notes.txt", "x", true));

        var release = await _github.GetReleaseAsync("a", "b", null, default);

        Assert.Equal("v1.0", release.Tag);
        Assert.Equal([("Mod.zip", 3L), ("Mod.7Z", 2L)], release.Archives.Select(f => (f.Name, f.Size)));
        Assert.Equal(["https://api.github.com/repos/a/b/releases/latest"], _site.Asked);
    }

    [Fact]
    public async Task A_tag_is_escaped()
    {
        _site.Release("tags/release%2F1.0%2Bspt5", "release/1.0+spt5", ("Mod.zip", "abc", true));

        var file = await _github.DownloadAsync(new GitHubSource("a", "b", "release/1.0+spt5", "Mod.zip"), default);

        Assert.Equal("abc", File.ReadAllText(file));
        Assert.Equal("https://github.com/a/b/releases/download/release%2F1.0%2Bspt5/Mod.zip", _site.Asked[^1]);
    }

    [Fact]
    public async Task Without_a_release_it_says_what_may_be_wrong()
    {
        var newest = await Assert.ThrowsAsync<NoReleaseException>(() => _github.GetReleaseAsync("a", "b", null, default));
        var tagged = await Assert.ThrowsAsync<ModRefusedException>(() => _github.GetReleaseAsync("a", "b", "v9", default));

        Assert.Contains("private", newest.Message);
        Assert.Contains("pre-release", newest.Message);
        Assert.Contains("v9", tagged.Message);
    }

    [Fact]
    public async Task Answers_are_kept_for_two_hours()
    {
        _site.Release("latest", "v1.0", ("Mod.zip", "abc", true));

        await _github.GetReleaseAsync("a", "b", null, default);
        await _github.GetReleaseAsync("A", "B", null, default);
        await _github.GetReleaseAsync("a", "b", "v1.0", default); // The newest one is this one.
        _time.Advance(TimeSpan.FromMinutes(119));
        await _github.GetReleaseAsync("a", "b", null, default);
        Assert.Single(_site.Asked);

        _time.Advance(TimeSpan.FromMinutes(2));
        await _github.GetReleaseAsync("a", "b", null, default);
        Assert.Equal(2, _site.Asked.Count);
    }

    [Fact]
    public async Task A_refresh_forgets_answers_over_a_minute_old()
    {
        _site.Release("latest", "v1.0", ("Mod.zip", "abc", true));
        await _github.GetReleaseAsync("a", "b", null, default);

        _github.Refresh();
        await _github.GetReleaseAsync("a", "b", null, default);
        Assert.Single(_site.Asked);

        _time.Advance(TimeSpan.FromSeconds(61));
        _github.Refresh();
        await _github.GetReleaseAsync("a", "b", null, default);
        Assert.Equal(2, _site.Asked.Count);
    }

    [Fact]
    public async Task A_question_by_the_user_gets_a_new_answer_or_else_the_kept_one()
    {
        _site.Release("latest", "v1.0", ("Mod.zip", "abc", true));
        await _github.GetReleaseAsync("a", "b", null, default);
        _site.Release("latest", "v2.0", ("Mod.zip", "abc", true));
        _time.Advance(TimeSpan.FromSeconds(61));

        Assert.Equal("v1.0", (await _github.GetReleaseAsync("a", "b", null, default)).Tag);
        Assert.Equal("v2.0", (await _github.GetReleaseAsync("a", "b", null, default, askNow: true)).Tag);

        _time.Advance(TimeSpan.FromSeconds(61));
        _site.Trouble = () => new HttpResponseMessage(HttpStatusCode.BadGateway);
        Assert.Equal("v2.0", (await _github.GetReleaseAsync("a", "b", null, default, askNow: true)).Tag);
    }

    [Fact]
    public async Task The_list_has_only_full_releases_and_is_kept_when_GitHub_is_away()
    {
        static string Entry(string tag, bool draft, bool pre) =>
            $$"""{"tag_name":"{{tag}}","draft":{{(draft ? "true" : "false")}},"prerelease":{{(pre ? "true" : "false")}},"body":"Notes of {{tag}}","assets":[{"name":"Mod.zip","size":3}]}""";
        _site.List = $"[{Entry("v3", true, false)},{Entry("v2-beta", false, true)},{Entry("v1", false, false)}]";

        var release = Assert.Single(await _github.GetReleasesAsync("a", "b", default));
        Assert.Equal(("v1", "Notes of v1", "Mod.zip"), (release.Tag, release.Notes, release.Archives[0].Name));
        await _github.GetReleasesAsync("A", "b", default);
        Assert.Single(_site.Asked);

        _time.Advance(TimeSpan.FromHours(3));
        _site.Trouble = () => new HttpResponseMessage(HttpStatusCode.BadGateway);
        Assert.Single(await _github.GetReleasesAsync("a", "b", default));
        Assert.Equal(2, _site.Asked.Count);

        _site.Trouble = null;
        _site.List = null;
        await Assert.ThrowsAsync<NoReleaseException>(() => _github.GetReleasesAsync("a", "b", default));
    }

    [Fact]
    public async Task The_day_of_a_release_is_read()
    {
        _site.Release("latest", "v1.0", ("Mod.zip", "abc", true));

        var release = await _github.GetReleaseAsync("a", "b", null, default);
        Assert.Equal(new DateTimeOffset(2026, 1, 2, 3, 4, 5, TimeSpan.Zero), release.Published);
        Assert.Equal("Notes of " + release.Tag, release.Notes);
    }

    [Fact]
    public async Task At_the_limit_nothing_is_asked_until_GitHub_allows_it()
    {
        _site.Release("latest", "v1.0", ("Mod.zip", "abc", true));
        _site.Trouble = () =>
        {
            var answer = new HttpResponseMessage(HttpStatusCode.Forbidden);
            answer.Headers.Add("x-ratelimit-remaining", "0");
            answer.Headers.Add("x-ratelimit-reset", (_time.GetUtcNow() + TimeSpan.FromMinutes(30)).ToUnixTimeSeconds().ToString());
            return answer;
        };

        var first = await Assert.ThrowsAsync<GitHubUnavailableException>(() => _github.GetReleaseAsync("a", "b", null, default));
        Assert.Contains("30 minutes", first.Message);
        _site.Trouble = null;
        _time.Advance(TimeSpan.FromMinutes(29));
        await Assert.ThrowsAsync<GitHubUnavailableException>(() => _github.GetReleaseAsync("a", "b", null, default));
        Assert.Single(_site.Asked);

        _time.Advance(TimeSpan.FromMinutes(1));
        await _github.GetReleaseAsync("a", "b", null, default);
    }

    [Theory]
    [InlineData("error")]
    [InlineData("offline")]
    [InlineData("nonsense")]
    public async Task Trouble_is_told_plainly(string kind)
    {
        _site.Trouble = () => kind switch
        {
            "error" => new HttpResponseMessage(HttpStatusCode.BadGateway),
            "offline" => throw new HttpRequestException("socket"),
            _ => new HttpResponseMessage { Content = new StringContent("[1]") },
        };

        await Assert.ThrowsAsync<GitHubUnavailableException>(() => _github.GetReleaseAsync("a", "b", null, default));
    }

    // ---- Downloads ----

    private static readonly GitHubSource Mod = new("a", "b", "v1.0", "Mod.zip");

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_file_is_downloaded_with_or_without_a_checksum(bool checksum)
    {
        _site.Release("tags/v1.0", "v1.0", ("Mod.zip", "abc", checksum));

        Assert.Equal("abc", File.ReadAllText(await _github.DownloadAsync(Mod, default)));
        Assert.Single(Kept);
    }

    [Fact]
    public async Task A_file_with_another_checksum_is_refused()
    {
        _site.Release("tags/v1.0", "v1.0", ("Mod.zip", "abc", true));
        _site.Files["Mod.zip"] = () => new HttpResponseMessage { Content = new StringContent("abd") };

        var e = await Assert.ThrowsAsync<ModRefusedException>(() => _github.DownloadAsync(Mod, default));

        Assert.Contains("checksum", e.Message);
        Assert.Empty(Kept);
    }

    [Fact]
    public async Task A_file_that_is_gone_is_refused()
    {
        _site.Release("tags/v1.0", "v1.0", ("Other.zip", "abc", true));

        Assert.Contains("Mod.zip", (await Assert.ThrowsAsync<ModRefusedException>(() => _github.DownloadAsync(Mod, default))).Message);
    }

    [Fact]
    public async Task A_file_over_1_GB_is_not_downloaded()
    {
        _site.Release("tags/v1.0", "v1.0", UploadFolder.MaxBytes + 1, ("Mod.zip", "abc", true));

        Assert.Equal(UploadFolder.TooLarge, (await Assert.ThrowsAsync<ModRefusedException>(() => _github.DownloadAsync(Mod, default))).Message);
        Assert.Single(_site.Asked);
    }

    [Theory]
    [InlineData("cut off")]
    [InlineData("too short")]
    [InlineData("to http")]
    [InlineData("gone")]
    public async Task A_broken_download_leaves_nothing(string kind)
    {
        _site.Release("tags/v1.0", "v1.0", ("Mod.zip", "abc", false));
        _site.Files["Mod.zip"] = () => kind switch
        {
            "cut off" => new HttpResponseMessage { Content = new StreamContent(new SlowStream(_ => throw new IOException("reset"))) },
            "too short" => new HttpResponseMessage { Content = new StringContent("ab") },
            // The real handler follows redirects, except those that leave https, which it hands back.
            "to http" => new HttpResponseMessage(HttpStatusCode.Redirect) { Headers = { Location = new Uri("http://example.test/") } },
            _ => new HttpResponseMessage(HttpStatusCode.NotFound),
        };

        await Assert.ThrowsAsync<GitHubUnavailableException>(() => _github.DownloadAsync(Mod, default));

        Assert.Empty(Kept);
    }

    [Fact]
    public async Task A_download_that_stands_still_is_given_up()
    {
        _site.Release("tags/v1.0", "v1.0", ("Mod.zip", "abc", false));
        _site.Files["Mod.zip"] = () => new HttpResponseMessage { Content = new StreamContent(new SlowStream(ct => Task.Delay(Timeout.Infinite, ct))) };

        var download = _github.DownloadAsync(Mod, default);
        await _time.TimerStarted(TimeSpan.FromSeconds(60));
        _time.Advance(TimeSpan.FromSeconds(60));

        await Assert.ThrowsAsync<GitHubUnavailableException>(() => download);
        Assert.Empty(Kept);
    }

    [Fact]
    public async Task A_cancelled_download_leaves_nothing()
    {
        _site.Release("tags/v1.0", "v1.0", ("Mod.zip", "abc", false));
        _site.Files["Mod.zip"] = () => new HttpResponseMessage { Content = new StreamContent(new SlowStream(ct => Task.Delay(Timeout.Infinite, ct))) };
        using var cancel = new CancellationTokenSource();

        var download = _github.DownloadAsync(Mod, cancel.Token);
        await _time.TimerStarted(TimeSpan.FromSeconds(60));
        cancel.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => download);
        Assert.Empty(Kept);
    }

    // ---- Updates ----

    [Theory]
    [InlineData("Mod-1.0.zip", "Mod-1.0.1.zip", "Mod-1.0.1.zip", "Mod-Extras-1.0.1.zip")]
    [InlineData("Mod_v1.zip", "Mod_v2.zip", "Mod_v2.zip", "Other_v2.zip")]
    [InlineData("Mod.zip", "Mod.zip", "Mod.zip", "Mod-2.0.zip")]
    [InlineData("Mod.zip", "Renamed.7z", "Renamed.7z")]
    [InlineData("Mod.zip", null, "A.zip", "B.zip")]
    [InlineData("Mod-1.0.zip", null, "Mod-4.1.zip", "Mod-5.0.zip")]
    [InlineData("Mod.zip", null)]
    public void An_update_takes_the_same_file_or_the_only_one(string previous, string? chosen, params string[] archives) =>
        Assert.Equal(chosen, GitHubUpdates.Choose(previous, archives.Select(a => new GitHubFile(a, 1, null)).ToList())?.Name);

    [Theory]
    [InlineData("1.0", "v1.1", true)]
    [InlineData("1.1-beta", "1.1", true)]
    [InlineData("v1.9", "v1.10", true)]
    [InlineData("1.0.0", "v1.0", false)]
    [InlineData("1.1", "1.0", false)]
    [InlineData("spring", "spring", false)]
    public void Newer_is_a_higher_version(string installed, string newest, bool newer) =>
        Assert.Equal(newer, IsNewer(installed, 1, newest, 1));

    [Theory]
    [InlineData("spring", 1, "summer", 2, true)]
    [InlineData("release-2", 2, "release-1", 1, false)]
    [InlineData("beta-2.0", 2, "1.9", 1, false)]
    [InlineData("release-1", null, "release-2", 2, false)]
    public void Without_version_numbers_the_later_release_is_newer(string installed, int? then, string newest, int? now, bool newer) =>
        Assert.Equal(newer, IsNewer(installed, then, newest, now));

    private static bool IsNewer(string installed, int? then, string newest, int? now)
    {
        return GitHubUpdates.IsNewer(new GitHubSource("a", "b", installed, "Mod.zip", Day(then)), new GitHubRelease(newest, [], Day(now)));

        static DateTimeOffset? Day(int? day) => day is { } d ? new DateTimeOffset(2026, 1, d, 0, 0, 0, TimeSpan.Zero) : null;
    }

    /// <summary>GitHub's two sites for the repository a/b.</summary>
    private sealed class FakeSite : HttpMessageHandler
    {
        private readonly Dictionary<string, string> _releases = [];

        public List<string> Asked { get; } = [];
        public string? List { get; set; }
        public Dictionary<string, Func<HttpResponseMessage>> Files { get; } = [];
        public Func<HttpResponseMessage>? Trouble { get; set; }

        public void Release(string path, string tag, params (string Name, string Text, bool Checksum)[] files) => Release(path, tag, null, files);

        public void Release(string path, string tag, long? size, params (string Name, string Text, bool Checksum)[] files)
        {
            _releases[path] = JsonSerializer.Serialize(new
            {
                tag_name = tag,
                published_at = "2026-01-02T03:04:05Z",
                body = "Notes of " + tag,
                assets = files.Select(f => new
                {
                    name = f.Name,
                    size = size ?? f.Text.Length,
                    digest = f.Checksum ? "sha256:" + Convert.ToHexStringLower(SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(f.Text))) : null,
                    browser_download_url = "https://evil.test/" + f.Name, // Never used.
                }),
            });
            foreach (var (name, text, _) in files) Files[name] = () => new HttpResponseMessage { Content = new StringContent(text) };
        }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Assert.Equal("SPT-Server-Manager", request.Headers.UserAgent.ToString());
            var address = request.RequestUri!.AbsoluteUri;
            Asked.Add(address);
            if (Trouble is { } trouble) return Task.FromResult(trouble());

            if (address.StartsWith("https://api.github.com/repos/", StringComparison.Ordinal) && address.EndsWith("/releases?per_page=50", StringComparison.Ordinal))
                return Task.FromResult(List is { } list
                    ? new HttpResponseMessage { Content = new StringContent(list) } : new HttpResponseMessage(HttpStatusCode.NotFound));
            const string api = "https://api.github.com/repos/a/b/releases/";
            if (address.StartsWith(api))
                return Task.FromResult(_releases.TryGetValue(address[api.Length..], out var json)
                    ? new HttpResponseMessage { Content = new StringContent(json) } : new HttpResponseMessage(HttpStatusCode.NotFound));
            Assert.StartsWith("https://github.com/a/b/releases/download/", address);
            return Task.FromResult(Files[address.Split('/')[^1]]());
        }
    }

    /// <summary>A stream whose reads do what they are told, and give no data.</summary>
    private sealed class SlowStream(Func<CancellationToken, Task> read) : MemoryStream
    {
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default)
        {
            await read(ct);
            return 0;
        }
    }
}
