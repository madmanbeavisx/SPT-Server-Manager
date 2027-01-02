using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using System.Text.Json;
using Manager.Core.Archives;
using Manager.Core.Mods;

namespace Manager.Core.GitHub;

/// <summary>
/// Asks GitHub for releases and downloads their files (Adapter). Without a login GitHub allows 60 questions an hour,
/// so answers are kept (Cache-aside). Keep one instance. Only addresses made here are asked, and nothing about this
/// server is sent.
/// </summary>
public sealed class GitHubClient : IGitHub
{
    private const string Unreachable = "GitHub can't be reached. Check the internet connection, then try again.";
    private const string CutOff = "The download from GitHub was cut off. Try again.";

    private static readonly TimeSpan Life = TimeSpan.FromHours(2);
    private static readonly TimeSpan Fresh = TimeSpan.FromMinutes(1);

    private readonly HttpClient _http;
    private readonly TimeProvider _time;
    private readonly UploadFolder _uploads;
    private readonly ConcurrentDictionary<string, (DateTimeOffset Since, GitHubRelease Release)> _kept = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, (DateTimeOffset Since, IReadOnlyList<GitHubRelease> Releases)> _lists = new(StringComparer.Ordinal);
    private long _blockedUntil; // In ticks.

    /// <param name="handler">Must not follow redirects from https to http. See <see cref="CreateHandler"/>.</param>
    public GitHubClient(HttpMessageHandler handler, TimeProvider time, UploadFolder uploads)
    {
        _http = new HttpClient(handler, disposeHandler: false)
        {
            Timeout = TimeSpan.FromSeconds(20), // Until a download begins. After that, SteadyStream watches it.
            MaxResponseContentBufferSize = 8 * 1024 * 1024,
        };
        _http.DefaultRequestHeaders.UserAgent.ParseAdd("SPT-Server-Manager"); // GitHub wants a name.
        (_time, _uploads) = (time, uploads);
    }

    public static HttpMessageHandler CreateHandler() => new SocketsHttpHandler { UseCookies = false };

    public async Task<GitHubRelease> GetReleaseAsync(string owner, string repo, string? tag, CancellationToken ct, bool askNow = false)
    {
        var known = _kept.TryGetValue(KeyOf(owner, repo, tag), out var kept) && _time.GetUtcNow() - kept.Since < Life;
        if (known && (!askNow || _time.GetUtcNow() - kept.Since < Fresh)) return kept.Release;
        try
        {
            return await AskAsync(owner, repo, tag, ct);
        }
        catch (GitHubUnavailableException) when (known)
        {
            return kept.Release;
        }
    }

    public async Task<IReadOnlyList<GitHubRelease>> GetReleasesAsync(string owner, string repo, CancellationToken ct)
    {
        var key = KeyOf(owner, repo, null);
        var known = _lists.TryGetValue(key, out var kept);
        if (known && _time.GetUtcNow() - kept.Since < Life) return kept.Releases;
        try
        {
            var text = await AskAsync($"{owner}/{repo}/releases?per_page=50", ct)
                ?? throw new NoReleaseException($"{owner}/{repo} has no releases, or is private.");
            var releases = Read(text, answer => (IReadOnlyList<GitHubRelease>)answer.EnumerateArray()
                .Where(r => !r.GetProperty("prerelease").GetBoolean() && !r.GetProperty("draft").GetBoolean()).Select(ToRelease).ToList());
            _lists[key] = (_time.GetUtcNow(), releases);
            return releases;
        }
        catch (GitHubUnavailableException) when (known)
        {
            return kept.Releases;
        }
    }

    private async Task<GitHubRelease> AskAsync(string owner, string repo, string? tag, CancellationToken ct)
    {
        var path = tag is null ? "latest" : "tags/" + Uri.EscapeDataString(tag);
        var text = await AskAsync($"{owner}/{repo}/releases/{path}", ct)
            ?? throw (tag is null
                ? new NoReleaseException($"{owner}/{repo} has no release to install. It may be private, or only have a pre-release or source code. For a pre-release, paste its own link.")
                : new ModRefusedException($"{owner}/{repo} has no release {tag}, or is private."));

        var release = Read(text, ToRelease);
        var entry = (_time.GetUtcNow(), release);
        _kept[KeyOf(owner, repo, tag)] = entry;
        _kept[KeyOf(owner, repo, release.Tag)] = entry;
        return release;
    }

    /// <summary>Null if GitHub does not have it.</summary>
    private async Task<string?> AskAsync(string path, CancellationToken ct)
    {
        ThrowIfBlocked();
        using var answer = await SendAsync("https://api.github.com/repos/" + path, HttpCompletionOption.ResponseContentRead, ct);
        if (answer.StatusCode == HttpStatusCode.NotFound) return null;
        if (answer.StatusCode is HttpStatusCode.Forbidden or HttpStatusCode.TooManyRequests)
        {
            Interlocked.Exchange(ref _blockedUntil, AllowedAgain(answer).Ticks);
            ThrowIfBlocked();
        }
        if (!answer.IsSuccessStatusCode) throw new GitHubUnavailableException($"GitHub answered with error {(int)answer.StatusCode}. Try again later.");
        return await answer.Content.ReadAsStringAsync(ct);
    }

    public async Task<string> DownloadAsync(GitHubSource source, CancellationToken ct)
    {
        var release = await GetReleaseAsync(source.Owner, source.Repo, source.Tag, ct);
        var file = release.Archives.FirstOrDefault(f => f.Name == source.File)
            ?? throw new ModRefusedException($"Release {source.Tag} of {source.Owner}/{source.Repo} has no file {source.File}.");
        if (file.Size > UploadFolder.MaxBytes) throw new ModRefusedException(UploadFolder.TooLarge);

        using var answer = await SendAsync(source.Link, HttpCompletionOption.ResponseHeadersRead, ct);
        if (!answer.IsSuccessStatusCode) throw new GitHubUnavailableException("GitHub can't send this file. Try again later.");

        string saved;
        SteadyStream content;
        try
        {
            await using (content = new SteadyStream(await answer.Content.ReadAsStreamAsync(ct), _time))
                saved = await _uploads.SaveAsync(content, ct);
        }
        catch (Exception e) when (e is HttpRequestException or SteadyStream.CutOffException || e is OperationCanceledException && !ct.IsCancellationRequested)
        {
            throw new GitHubUnavailableException(CutOff);
        }

        if (content.Total == file.Size && (file.Sha256 is null || file.Sha256.Equals(content.Sha256(), StringComparison.OrdinalIgnoreCase)))
            return saved;
        _uploads.Delete(saved);
        _kept.TryRemove(KeyOf(source.Owner, source.Repo, source.Tag), out _); // The author may have replaced the file.
        throw content.Total < file.Size ? new GitHubUnavailableException(CutOff)
            : new ModRefusedException("The download does not match GitHub's checksum, so it was not used. Try again.");
    }

    public void Refresh()
    {
        var now = _time.GetUtcNow();
        foreach (var old in _kept.Where(e => now - e.Value.Since >= Fresh).ToList()) _kept.TryRemove(old);
        foreach (var old in _lists.Where(e => now - e.Value.Since >= Fresh).ToList()) _lists.TryRemove(old);
    }

    // GitHub does not tell upper from lower case in names, but it does in tags.
    private static string KeyOf(string owner, string repo, string? tag) => $"{owner}/{repo}".ToLowerInvariant() + (tag is null ? "" : "/" + tag);

    private async Task<HttpResponseMessage> SendAsync(string address, HttpCompletionOption completion, CancellationToken ct)
    {
        try
        {
            return await _http.GetAsync(address, completion, ct);
        }
        catch (Exception e) when (e is HttpRequestException or IOException || e is OperationCanceledException && !ct.IsCancellationRequested)
        {
            throw new GitHubUnavailableException(Unreachable);
        }
    }

    private DateTimeOffset AllowedAgain(HttpResponseMessage answer)
    {
        var now = _time.GetUtcNow();
        var until = answer.Headers.RetryAfter?.Delta is { } wait ? now + wait
            : Header("x-ratelimit-remaining") == 0 && Header("x-ratelimit-reset") is { } reset and > 0 and < 253402300800
                ? DateTimeOffset.FromUnixTimeSeconds(reset) : now;
        // Neither at once again, nor never again if GitHub's clock is off.
        return until < now + Fresh ? now + Fresh : until > now + Life ? now + Life : until;

        long? Header(string name) =>
            answer.Headers.TryGetValues(name, out var values)
            && long.TryParse(values.First(), NumberStyles.None, CultureInfo.InvariantCulture, out var value) ? value : null;
    }

    private void ThrowIfBlocked()
    {
        var left = new DateTimeOffset(Interlocked.Read(ref _blockedUntil), TimeSpan.Zero) - _time.GetUtcNow();
        if (left <= TimeSpan.Zero) return;
        var minutes = (int)Math.Ceiling(left.TotalMinutes);
        throw new GitHubUnavailableException(
            $"GitHub takes no more questions from this server's address for now. Try again in {(minutes == 1 ? "a minute" : $"{minutes} minutes")}.");
    }

    private static T Read<T>(string json, Func<JsonElement, T> map)
    {
        try
        {
            using var answer = JsonDocument.Parse(json);
            return map(answer.RootElement);
        }
        catch (Exception e) when (e is JsonException or KeyNotFoundException or InvalidOperationException or FormatException)
        {
            throw new GitHubUnavailableException("GitHub sent an answer that can't be read.");
        }
    }

    private static GitHubRelease ToRelease(JsonElement release)
    {
        const string sha256 = "sha256:";
        var archives = new List<GitHubFile>();
        foreach (var file in release.GetProperty("assets").EnumerateArray())
        {
            var name = file.GetProperty("name").GetString() ?? "";
            if (!GitHubLink.IsArchive(name)) continue;
            var digest = file.TryGetProperty("digest", out var value) ? value.GetString() : null;
            archives.Add(new GitHubFile(name, file.GetProperty("size").GetInt64(),
                digest?.StartsWith(sha256, StringComparison.Ordinal) == true ? digest[sha256.Length..] : null));
        }
        return new GitHubRelease(release.GetProperty("tag_name").GetString() ?? throw new JsonException(), archives,
            release.TryGetProperty("published_at", out var day) && day.ValueKind == JsonValueKind.String ? day.GetDateTimeOffset() : null,
            release.TryGetProperty("body", out var body) && body.ValueKind == JsonValueKind.String ? body.GetString() : null);
    }
}
