using System.Collections.Concurrent;
using System.Net;
using System.Text.Json;
using Manager.Core.Archives;
using Manager.Core.Mods;

namespace Manager.Core.Forge;

/// <summary>
/// Talks to the Forge's API. Adapter: turns its JSON into the manager's own types.
/// Answers are kept as long as the Forge asks for (cache-aside), and downloads run one at a time.
/// Keep one instance, so that the cache, the request limits and the download queue are shared.
/// </summary>
public class ForgeClient : IForgeClient
{
    private const string Host = "sp-mod.com";
    private const string BaseAddress = $"https://{Host}/api/v0";
    private const string UserAgent = "spt-server-manager/1.0";
    private const string Unreachable = "The Forge can't be reached.";
    private const string Unreadable = "The Forge sent an answer that can't be read.";
    private const int MaxRedirects = 10;

    // What the Forge asks of its users. It does not say how long a ban lasts, so the day is a guess.
    private static readonly TimeSpan Life = TimeSpan.FromHours(2);
    private static readonly TimeSpan UpdatesLife = TimeSpan.FromMinutes(30);
    private static readonly TimeSpan Fresh = TimeSpan.FromMinutes(1);
    private static readonly TimeSpan Blocked = TimeSpan.FromHours(1);
    private static readonly TimeSpan Banned = TimeSpan.FromDays(1);
    private static readonly int[] RetrySeconds = [5, 10, 20, 40];
    private static readonly TimeSpan LongestWait = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan LongestSilence = TimeSpan.FromMinutes(1);

    private static readonly JsonSerializerOptions Options = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        RespectNullableAnnotations = true,
        RespectRequiredConstructorParameters = true,
    };

    private readonly HttpClient _http;
    private readonly TimeProvider _time;
    private readonly string _downloads;
    private readonly long _maxBytes;
    private readonly ConcurrentDictionary<string, (DateTimeOffset Since, object Value)> _cache = new();
    private readonly ForgeBudget _budget;
    private readonly SemaphoreSlim _downloadGate = new(1, 1);

    /// <param name="handler">Must not follow redirects itself; use <see cref="CreateHandler"/>.</param>
    public ForgeClient(HttpMessageHandler handler, TimeProvider time, string downloadFolder, long maxBytes = ModArchive.MaxBytes)
    {
        _http = new HttpClient(handler, disposeHandler: false);
        _time = time;
        _budget = new ForgeBudget(time);
        _downloads = downloadFolder;
        _maxBytes = maxBytes;
    }

    public static HttpMessageHandler CreateHandler() =>
        new SocketsHttpHandler { AllowAutoRedirect = false, UseCookies = false };

    public Task<IReadOnlyList<ForgeMod>> SearchAsync(string text, string sptVersion, CancellationToken ct) =>
        ReadAsync<IReadOnlyList<ForgeMod>, List<ModDto>>(
            $"/mods?query={Escape(text)}&filter[spt_version]={Escape(sptVersion)}&include=versions&per_page=20",
            mods => mods.Select(m => ToMod(m, Newest(m.Versions ?? [], sptVersion, null))).ToList(),
            ct);

    public async Task<ForgeMod> GetModAsync(int modId, string sptVersion, string? version, CancellationToken ct)
    {
        var mod = await ReadAsync<ModDto, ModDto>($"/mod/{modId}", m => m, ct);
        var versions = await ReadAsync<List<VersionDto>, List<VersionDto>>(
            $"/mod/{modId}/versions?filter[spt_version]={Escape(sptVersion)}&per_page=50&sort=-version", NoGaps, ct);
        return ToMod(mod, Newest(versions, sptVersion, version));
    }

    public Task<IReadOnlyList<string>> GetFilesAsync(int modId, int versionId, CancellationToken ct) =>
        ReadAsync<IReadOnlyList<string>, FileTreeDto>(
            $"/mod/{modId}/versions/{versionId}/file-tree", tree => NoGaps(tree.Files), ct, ifNotFound: [], extra: true);

    public Task<IReadOnlyList<ForgeDependency>> GetDependenciesAsync(int modId, string version, string sptVersion, CancellationToken ct)
    {
        var pair = $"{modId}:{version.Trim()}";
        return ReadAsync<IReadOnlyList<ForgeDependency>, JsonElement>(
            $"/mods/dependencies?mods={Escape(pair)}&spt_version={Escape(sptVersion)}",
            data =>
            {
                // A mod without dependencies has an empty list; a missing entry means the Forge doesn't know it.
                if (data.ValueKind != JsonValueKind.Object || !data.TryGetProperty(pair, out var nodes))
                    throw new ForgeUnavailableException("The Forge doesn't know this mod version.");
                return ToDependencies(nodes.Deserialize<List<DependencyDto>>(Options) ?? throw new JsonException());
            },
            ct);
    }

    public async Task<IReadOnlyDictionary<int, IReadOnlyList<ForgeDependency>>> GetDependenciesAsync(
        IReadOnlyDictionary<int, string> mods, string sptVersion, CancellationToken ct)
    {
        if (mods.Count == 0) return new Dictionary<int, IReadOnlyList<ForgeDependency>>();
        var pairs = mods.OrderBy(m => m.Key).ToDictionary(m => $"{m.Key}:{m.Value.Trim()}", m => m.Key);
        return await ReadAsync<IReadOnlyDictionary<int, IReadOnlyList<ForgeDependency>>, JsonElement>(
            $"/mods/dependencies?mods={Escape(string.Join(',', pairs.Keys))}&spt_version={Escape(sptVersion)}",
            data => data.ValueKind == JsonValueKind.Array && data.GetArrayLength() == 0 // PHP's way to write an empty object.
                ? new Dictionary<int, IReadOnlyList<ForgeDependency>>()
                : data.EnumerateObject().Where(entry => pairs.ContainsKey(entry.Name)).ToDictionary(
                    entry => pairs[entry.Name],
                    entry => ToDependencies(entry.Value.Deserialize<List<DependencyDto>>(Options) ?? throw new JsonException())),
            ct, extra: true, life: UpdatesLife);
    }

    public Task<IReadOnlyDictionary<int, IReadOnlyList<string>>> GetAcceptedAsync(int modId, string version, CancellationToken ct) =>
        ReadAsync<IReadOnlyDictionary<int, IReadOnlyList<string>>, List<NeedsDto>>(
            $"/mod/{modId}/versions?include=dependencies&filter%5Bversion%5D={Escape(version.Trim())}",
            versions => (versions.FirstOrDefault(v => ModVersionOrder.Same(v.Version, version))?.Dependencies ?? [])
                .ToDictionary(need => need.Id, need => (IReadOnlyList<string>)(need.Versions ?? []).Select(v => v.Version).ToList()),
            ct, extra: true);

    public Task<IReadOnlyList<ReleaseNotes>> GetNotesAsync(int modId, CancellationToken ct) =>
        ReadAsync<IReadOnlyList<ReleaseNotes>, List<NotesDto>>(
            $"/mod/{modId}/versions?per_page=20&sort=-version",
            versions => versions.Select(v => new ReleaseNotes(v.Version, v.Description ?? "")).ToList(),
            ct, ifNotFound: [], extra: true, life: UpdatesLife);

    public async Task<SptRelease?> GetNewestSptAsync(CancellationToken ct)
    {
        var releases = await ReadAsync<List<SptDto>, List<SptDto>>("/spt/versions?per_page=20&sort=-version", NoGaps, ct);
        return releases
            .Where(r => string.IsNullOrEmpty(r.VersionLabels))
            .OrderByDescending(r => r.Version, ModVersionOrder.Instance)
            .Select(r => new SptRelease(r.Version, r.Link ?? ""))
            .FirstOrDefault();
    }

    public async Task<UpdateReport> GetUpdatesAsync(IReadOnlyDictionary<int, string> installed, string sptVersion, CancellationToken ct)
    {
        if (installed.Count == 0)
            return new UpdateReport(new Dictionary<int, ForgeVersion>(), new Dictionary<int, string>(), new HashSet<int>());

        var mods = string.Join(',', installed.OrderBy(m => m.Key).Select(m => $"{m.Key}:{m.Value.Trim()}"));
        return await ReadAsync<UpdateReport, UpdatesDto>(
            $"/mods/updates?mods={Escape(mods)}&spt_version={Escape(sptVersion)}",
            data => new UpdateReport(
                data.Updates.ToDictionary(u => u.CurrentVersion.ModId, u => ToVersion(u.RecommendedVersion)),
                data.BlockedUpdates.ToDictionary(b => b.CurrentVersion.ModId, Reason),
                data.IncompatibleWithSpt.Select(m => m.ModId).ToHashSet()),
            ct, life: UpdatesLife);
    }

    public void Refresh()
    {
        var now = _time.GetUtcNow();
        foreach (var old in _cache.Where(e => now - e.Value.Since >= Fresh).ToList()) _cache.TryRemove(old);
    }

    public async Task<string> DownloadAsync(int modId, ForgeVersion version, CancellationToken ct)
    {
        var file = Path.Combine(_downloads, DownloadFolder.NameOf(modId, version.Id));
        await _downloadGate.WaitAsync(ct);
        try
        {
            if (File.Exists(file)) return file;

            Directory.CreateDirectory(_downloads);
            var part = file + DownloadFolder.Part;
            try
            {
                await FetchAsync(version.Link, part, ct);
                File.Move(part, file, overwrite: true);
            }
            finally
            {
                File.Delete(part);
            }
            return file;
        }
        finally
        {
            _downloadGate.Release();
        }
    }

    private async Task FetchAsync(string link, string part, CancellationToken ct)
    {
        using var response = await FollowAsync(link, ct);
        if (!response.IsSuccessStatusCode) throw new ForgeUnavailableException("The Forge can't send this file.");

        var announced = response.Content.Headers.ContentLength;
        if (announced > _maxBytes) throw TooLarge();

        using var silence = CancellationTokenSource.CreateLinkedTokenSource(ct);
        silence.CancelAfter(LongestSilence);
        await using var source = await NetworkAsync(() => response.Content.ReadAsStreamAsync(silence.Token), ct);
        await using var target = File.Create(part);

        var buffer = new byte[81920];
        long total = 0;
        while (true)
        {
            silence.CancelAfter(LongestSilence);
            var read = await NetworkAsync(() => source.ReadAsync(buffer, silence.Token).AsTask(), ct);
            if (read == 0) break;
            total += read;
            if (total > _maxBytes) throw TooLarge();
            await target.WriteAsync(buffer.AsMemory(0, read), ct);
        }

        if (announced is { } length && total != length)
            throw new ForgeUnavailableException("The download was cut off.");

        static ModRefusedException TooLarge() => new("This download is over 2 GB.");
    }

    // Redirects are followed here, so that none of them can leave https.
    private async Task<HttpResponseMessage> FollowAsync(string link, CancellationToken ct)
    {
        if (!Uri.TryCreate(link, UriKind.Absolute, out var address)) throw Unsafe();

        for (var hop = 0; hop <= MaxRedirects; hop++)
        {
            if (address.Scheme != Uri.UriSchemeHttps) throw Unsafe();

            var response = await SendAsync(address, HttpCompletionOption.ResponseHeadersRead, ct);
            if ((int)response.StatusCode is not (301 or 302 or 303 or 307 or 308)) return response;

            var next = response.Headers.Location;
            response.Dispose();
            address = next is null ? throw Unsafe() : new Uri(address, next);
        }
        throw Unsafe();

        static ForgeUnavailableException Unsafe() => new("The download link can't be followed safely.");
    }

    // Sends a GET. Other sites than the Forge are asked again while they say they are busy. The Forge blocks for an hour
    // instead, in which every further request would be in vain.
    private async Task<HttpResponseMessage> SendAsync(Uri address, HttpCompletionOption completion, CancellationToken ct, bool extra = false)
    {
        var forge = address.Host == Host;
        for (var attempt = 0; ; attempt++)
        {
            if (forge) await _budget.SpendAsync(extra, ct);
            using var request = new HttpRequestMessage(HttpMethod.Get, address);
            request.Headers.TryAddWithoutValidation("User-Agent", UserAgent);
            var response = await NetworkAsync(() => _http.SendAsync(request, completion, ct), ct);
            if (response.StatusCode != HttpStatusCode.TooManyRequests) return response;

            var asked = response.Headers.RetryAfter;
            response.Dispose();
            if (forge)
            {
                var length = asked?.Delta ?? asked?.Date - _time.GetUtcNow() ?? Blocked;
                _budget.Block(length > Blocked ? length : Blocked);
                _budget.ThrowIfBlocked();
            }
            if (attempt == RetrySeconds.Length)
                throw new ForgeUnavailableException("The download site is busy. Try again later.");

            var wait = asked?.Delta ?? asked?.Date - _time.GetUtcNow() ?? TimeSpan.FromSeconds(RetrySeconds[attempt]);
            wait = TimeSpan.FromTicks(Math.Clamp(wait.Ticks, 0, LongestWait.Ticks));
            await Task.Delay(wait, _time, ct);
        }
    }

    // Turns network trouble, including timeouts, into one plain message. A cancellation by the caller stays one.
    private static async Task<T> NetworkAsync<T>(Func<Task<T>> action, CancellationToken ct)
    {
        try
        {
            return await action();
        }
        catch (Exception e) when (e is HttpRequestException or IOException
            || e is OperationCanceledException && !ct.IsCancellationRequested)
        {
            throw new ForgeUnavailableException(Unreachable);
        }
    }

    private async Task<TResult> ReadAsync<TResult, TData>(
        string path, Func<TData, TResult> map, CancellationToken ct, TResult? ifNotFound = null, bool extra = false, TimeSpan? life = null)
        where TResult : class
    {
        ct.ThrowIfCancellationRequested();
        var now = _time.GetUtcNow();
        if (_cache.TryGetValue(path, out var kept) && now - kept.Since < (life ?? Life)) return (TResult)kept.Value;

        using var response = await SendAsync(new Uri(BaseAddress + path), HttpCompletionOption.ResponseContentRead, ct, extra);
        if (response.StatusCode == HttpStatusCode.NotFound && ifNotFound is not null) return Keep(ifNotFound);
        if (response.StatusCode == HttpStatusCode.Forbidden)
        {
            _budget.Block(Banned);
            _budget.ThrowIfBlocked();
        }
        if (!response.IsSuccessStatusCode)
            throw new ForgeUnavailableException($"The Forge answered with error {(int)response.StatusCode}.");
        var body = await NetworkAsync(() => response.Content.ReadAsStringAsync(ct), ct);
        return Keep(Parse(body, map));

        TResult Keep(TResult result)
        {
            foreach (var old in _cache.Where(e => now - e.Value.Since >= Life).ToList()) _cache.TryRemove(old);
            _cache[path] = (_time.GetUtcNow(), result);
            return result;
        }
    }

    private static TResult Parse<TResult, TData>(string body, Func<TData, TResult> map)
    {
        try
        {
            var envelope = JsonSerializer.Deserialize<Envelope<TData>>(body, Options);
            if (envelope is not { Success: true, Data: { } data }) throw new ForgeUnavailableException(Unreadable);
            return map(data);
        }
        // Null entries in lists get past the serializer, and repeated IDs break the dictionaries.
        catch (Exception e) when (e is JsonException or NullReferenceException or ArgumentException or InvalidOperationException)
        {
            throw new ForgeUnavailableException(Unreadable);
        }
    }

    // The serializer lets null entries in lists through. Such an answer must not be kept or handed on.
    private static List<T> NoGaps<T>(List<T> list) =>
        list.Contains(default!) ? throw new ForgeUnavailableException(Unreadable) : list;

    private static string Escape(string value) => Uri.EscapeDataString(value);

    private static ForgeVersion? Newest(IEnumerable<VersionDto> versions, string sptVersion, string? wanted) =>
        versions
            .Where(v => wanted is null || v.Version == wanted.Trim())
            .Where(v => SptConstraint.Accepts(v.SptVersionConstraint, sptVersion))
            .OrderByDescending(v => v.Version, ModVersionOrder.Instance)
            .Select(v => ToVersion(v))
            .FirstOrDefault();

    private static ForgeMod ToMod(ModDto mod, ForgeVersion? version) =>
        new(mod.Id, mod.Guid ?? "", mod.Name, mod.Teaser ?? "", mod.DetailUrl ?? "", version);

    private static ForgeVersion ToVersion(VersionDto v) =>
        new(v.Id, v.Version, v.Link, v.ContentLength, v.FikaCompatibility ?? "unknown");

    private static IReadOnlyList<ForgeDependency> ToDependencies(IEnumerable<DependencyDto> nodes) =>
        nodes.Select(n => new ForgeDependency(
            n.Id,
            n.Name,
            n.LatestCompatibleVersion is { } version ? ToVersion(version) : null,
            n.Conflict,
            ToDependencies(n.Dependencies))).ToList();

    private static string Reason(BlockedDto blocked)
    {
        var needs = (blocked.BlockingMods ?? []).Select(m => $"{m.ModName} needs version {m.Constraint}.").ToList();
        return needs.Count > 0 ? string.Join(' ', needs) : "Another mod does not allow this update.";
    }

    // The parts of the Forge's answers that are read.
    private sealed record Envelope<T>(bool Success, T? Data = default);
    private sealed record ModDto(int Id, string Name, string? Guid = null, string? Teaser = null, string? DetailUrl = null, List<VersionDto>? Versions = null);
    private sealed record VersionDto(int Id, string Version, string Link, long? ContentLength = null, string? FikaCompatibility = null, string? SptVersionConstraint = null);
    private sealed record NotesDto(string Version, string? Description = null);
    private sealed record NeedsDto(string Version, List<NeededDto>? Dependencies = null);
    private sealed record NeededDto(int Id, List<NeededVersionDto>? Versions = null);
    private sealed record NeededVersionDto(string Version);
    private sealed record SptDto(string Version, string? VersionLabels = null, string? Link = null);
    private sealed record FileTreeDto(List<string> Files);
    private sealed record DependencyDto(int Id, string Name, bool Conflict, List<DependencyDto> Dependencies, VersionDto? LatestCompatibleVersion = null);
    private sealed record UpdatesDto(List<UpdateDto> Updates, List<BlockedDto> BlockedUpdates, List<IncompatibleDto> IncompatibleWithSpt);
    private sealed record UpdateDto(InstalledDto CurrentVersion, VersionDto RecommendedVersion);
    private sealed record BlockedDto(InstalledDto CurrentVersion, List<BlockingDto>? BlockingMods = null);
    private sealed record BlockingDto(string ModName, string Constraint);
    private sealed record InstalledDto(int ModId);
    private sealed record IncompatibleDto(int ModId);
}
