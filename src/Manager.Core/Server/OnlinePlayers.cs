using System.Net.Http.Headers;
using System.Text.Json;
using System.Text.Json.Nodes;
using Manager.Core.Mods;

namespace Manager.Core.Server;

/// <param name="Place">The map the player is on, or "Hideout". Null if in neither.</param>
public sealed record OnlinePlayer(string Name, int Level, string? Place);

public interface IOnlinePlayers
{
    /// <summary>Who is playing now. Null if that is not known, for example because SPT is not running.</summary>
    Task<IReadOnlyList<OnlinePlayer>?> ReadAsync(CancellationToken ct);
}

/// <summary>
/// Asks Fika on this machine (Adapter). Fika wants the API key from its own settings. Mods can write those and answer
/// in Fika's place, so nothing here is trusted: any trouble only means that the players are not known.
/// </summary>
public sealed class FikaPlayers(ManagerPaths paths, int port = SptAddress.Port) : IOnlinePlayers, IDisposable
{
    private const int LongestAnswer = 1024 * 1024, MostPlayers = 200, LongestName = 80;
    internal const string Address = "fika/api/";
    internal static readonly string[] Questions = ["players", "headless"];

    private static readonly string[] Settings = ["fika-server", "assets", "configs", "fika.jsonc"];

    // Fika sends the number of the place.
    private static readonly string?[] Places =
    [
        null, "Hideout", "Factory", "Customs", "Woods", "Shoreline", "Interchange", "Reserve", "Streets of Tarkov",
        "Lighthouse", "Ground Zero", "The Lab", "The Labyrinth",
    ];

    private readonly HttpClient _http = SptAddress.CreateClient(port, LongestAnswer);

    public async Task<IReadOnlyList<OnlinePlayer>?> ReadAsync(CancellationToken ct)
    {
        try
        {
            if (Key() is not { } key) return null;
            var players = AskAsync(Questions[0], key, ct);
            var headless = AskAsync(Questions[1], key, ct);
            await Task.WhenAll(players, headless);

            // Headless clients host raids for others. Fika lists them as players too.
            var hosts = Items(await headless, "headlessClients").Select(Id).ToHashSet();
            return Items(await players, "players").Where(player => !hosts.Contains(Id(player)))
                .Take(MostPlayers).Select(Read)
                .OrderBy(player => player.Name, StringComparer.OrdinalIgnoreCase).ToList();
        }
        catch (Exception e) when (e is HttpRequestException or IOException or UnauthorizedAccessException or JsonException
            or InvalidOperationException or FormatException or ArgumentException || (e is OperationCanceledException && !ct.IsCancellationRequested))
        {
            return null;
        }
    }

    public void Dispose() => _http.Dispose();

    private string? Key()
    {
        if (LinkSafeFiles.IsLink(paths.UserMods) || LinkSafeFiles.FirstLink(paths.UserMods, Settings) >= 0) return null;
        return ConfigFiles.Read(LinkSafeFiles.Join(paths.UserMods, Settings), out var json) == FileState.Read
            && json?["server"]?["apiKey"]?.GetValue<string>() is { Length: > 0 } key ? key : null;
    }

    private async Task<JsonNode?> AskAsync(string what, string key, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, Address + what);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", key);
        using var response = await _http.SendAsync(request, ct);
        response.EnsureSuccessStatusCode();
        return JsonNode.Parse(await response.Content.ReadAsStringAsync(ct));
    }

    private static IEnumerable<JsonNode> Items(JsonNode? answer, string name) =>
        (answer?[name] ?? throw new JsonException()).AsArray().OfType<JsonNode>();

    private static string? Id(JsonNode item) => item["profileId"]?.GetValue<string>();

    private static OnlinePlayer Read(JsonNode player)
    {
        var name = player["nickname"]?.GetValue<string>() ?? "";
        var place = player["location"]?.GetValue<int>() ?? 0;
        return new OnlinePlayer(
            name.Length > LongestName ? name[..LongestName] : name,
            player["level"]?.GetValue<int>() ?? 0,
            place >= 0 && place < Places.Length ? Places[place] : null);
    }
}
