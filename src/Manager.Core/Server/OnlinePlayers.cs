using System.Text.Json.Nodes;

namespace Manager.Core.Server;

/// <param name="Place">The map the player is on, or "Hideout". Null if in neither.</param>
public sealed record OnlinePlayer(string Name, int Level, string? Place);

public interface IOnlinePlayers
{
    /// <summary>Who is playing now. Null if that is not known, for example because SPT is not running.</summary>
    Task<IReadOnlyList<OnlinePlayer>?> ReadAsync(CancellationToken ct);
}

/// <summary>
/// Asks Fika who plays. Nothing here is trusted: any trouble only means that the players are not known.
/// </summary>
public sealed class FikaPlayers(ManagerPaths paths, int port = SptAddress.Port) : IOnlinePlayers, IDisposable
{
    internal const int MostPlayers = 200;
    private const int LongestName = 80;
    internal const string Address = FikaApi.Address;
    internal static readonly string[] Questions = ["players", "headless"];

    // Fika sends the number of the place.
    private static readonly string?[] Places =
    [
        null, "Hideout", "Factory", "Customs", "Woods", "Shoreline", "Interchange", "Reserve", "Streets of Tarkov",
        "Lighthouse", "Ground Zero", "The Lab", "The Labyrinth",
    ];

    private readonly FikaApi _api = new(paths, port);

    public async Task<IReadOnlyList<OnlinePlayer>?> ReadAsync(CancellationToken ct)
    {
        try
        {
            if (_api.Key() is not { } key) return null;
            var players = _api.AskAsync(HttpMethod.Get, Questions[0], key, ct);
            var headless = _api.AskAsync(HttpMethod.Get, Questions[1], key, ct);
            await Task.WhenAll(players, headless);

            // Headless clients host raids for others. Fika lists them as players too.
            var hosts = FikaApi.Items(await headless, "headlessClients").Select(Id).ToHashSet();
            return FikaApi.Items(await players, "players").Where(player => !hosts.Contains(Id(player)))
                .Take(MostPlayers).Select(Read)
                .OrderBy(player => player.Name, StringComparer.OrdinalIgnoreCase).ToList();
        }
        catch (Exception e) when (FikaApi.IsTrouble(e, ct))
        {
            return null;
        }
    }

    public void Dispose() => _api.Dispose();

    internal static string? Id(JsonNode item) => item["profileId"]?.GetValue<string>();

    internal static OnlinePlayer Read(JsonNode player)
    {
        var name = player["nickname"]?.GetValue<string>() ?? "";
        var place = player["location"]?.GetValue<int>() ?? 0;
        return new OnlinePlayer(
            name.Length > LongestName ? name[..LongestName] : name,
            player["level"]?.GetValue<int>() ?? 0,
            place >= 0 && place < Places.Length ? Places[place] : null);
    }
}
