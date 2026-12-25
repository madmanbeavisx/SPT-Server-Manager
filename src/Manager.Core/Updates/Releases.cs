using System.Text.Json;

namespace Manager.Core.Updates;

/// <summary>A published version of the manager, with the page that says what is new.</summary>
public sealed record Release(Version Version, string Url);

public interface IReleases
{
    /// <summary>The newest one, or null if that cannot be found out now.</summary>
    Task<Release?> NewestAsync(CancellationToken ct);
}

/// <summary>Asks GitHub. Nothing about this server is sent.</summary>
public sealed class GitHubReleases(HttpClient http, string address) : IReleases
{
    public const string Address = "https://api.github.com/repos/madmanbeavisx/SPT-Server-Manager/releases/latest";
    private const string Pages = "https://github.com/madmanbeavisx/SPT-Server-Manager/releases/";

    public static HttpClient CreateClient()
    {
        var http = new HttpClient { Timeout = TimeSpan.FromSeconds(20), MaxResponseContentBufferSize = 1024 * 1024 };
        http.DefaultRequestHeaders.UserAgent.ParseAdd("SPT-Server-Manager"); // GitHub wants a name.
        return http;
    }

    public async Task<Release?> NewestAsync(CancellationToken ct)
    {
        try
        {
            using var answer = JsonDocument.Parse(await http.GetStringAsync(address, ct));
            var tag = answer.RootElement.GetProperty("tag_name").GetString();
            return tag is not null && Version.TryParse(tag.TrimStart('v'), out var version)
                ? new Release(version, Pages + "tag/v" + version) : null;
        }
        catch (Exception e) when (e is HttpRequestException or JsonException or KeyNotFoundException or InvalidOperationException
            || e is OperationCanceledException && !ct.IsCancellationRequested)
        {
            return null;
        }
    }
}
