using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Manager.Core.Mods;

namespace Manager.Core.Server;

/// <summary>
/// Asks Fika on this machine (Adapter). Fika wants the API key from its own settings. Mods can write those and answer
/// in Fika's place, so nothing it says is to be trusted.
/// </summary>
internal sealed class FikaApi(ManagerPaths paths, int port) : IDisposable
{
    public const string Address = "fika/api/";
    private const int LongestAnswer = 1024 * 1024;

    private static readonly string[] SettingsPath = ["fika-server", "assets", "configs", "fika.jsonc"];

    private readonly HttpClient _http = SptAddress.CreateClient(port, LongestAnswer);

    /// <summary>Fika's settings, or null if they are missing or reached through a link.</summary>
    public string? SettingsFile => LinkSafeFiles.IsLink(paths.UserMods) || LinkSafeFiles.FirstLink(paths.UserMods, SettingsPath) >= 0
        ? null : LinkSafeFiles.Join(paths.UserMods, SettingsPath);

    public JsonNode? Settings() => SettingsFile is { } file && ConfigFiles.Read(file, out var json) == FileState.Read ? json : null;

    /// <summary>What may be thrown because of Fika's settings or answers. It only means that nothing is known.</summary>
    public static bool IsTrouble(Exception e, CancellationToken ct) =>
        e is HttpRequestException or IOException or UnauthorizedAccessException or JsonException
            or InvalidOperationException or FormatException or ArgumentException || (e is OperationCanceledException && !ct.IsCancellationRequested);

    /// <summary>Null if there is no usable key.</summary>
    public string? Key() => Settings()?["server"]?["apiKey"]?.GetValue<string>() is { Length: > 0 } key ? key : null;

    public async Task<JsonNode?> AskAsync(HttpMethod method, string what, string key, CancellationToken ct) =>
        JsonNode.Parse(await SendAsync(method, what, key, null, ct));

    /// <summary>For requests that have no answer.</summary>
    public Task TellAsync(string what, string key, JsonObject body, CancellationToken ct) => SendAsync(HttpMethod.Post, what, key, body, ct);

    private async Task<string> SendAsync(HttpMethod method, string what, string key, JsonObject? body, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(method, Address + what);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", key);
        if (body is not null) request.Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json");
        using var response = await _http.SendAsync(request, ct);
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadAsStringAsync(ct);
    }

    public static IEnumerable<JsonNode> Items(JsonNode? answer, string name) =>
        (answer?[name] ?? throw new JsonException()).AsArray().OfType<JsonNode>();

    public void Dispose() => _http.Dispose();
}
