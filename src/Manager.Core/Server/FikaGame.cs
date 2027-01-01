using System.Text.Json;
using System.Text.Json.Nodes;

namespace Manager.Core.Server;

/// <param name="Place">The map the player is on, or "Hideout". Null if in neither.</param>
public sealed record GamePlayer(string Id, string Name, int Level, string? Place);

/// <summary>A raid that has loaded.</summary>
/// <param name="HeadlessId">The profile of the headless client that hosts it, or null if a player does.</param>
/// <param name="Map">Null if it is not known.</param>
/// <param name="Players">How many play. A headless host is not one of them.</param>
public sealed record GameRaid(string Id, string Host, string? HeadlessId, string? Map, int Players);

/// <param name="AnyRaid">Whether there is a raid, also one that still loads.</param>
public sealed record GameView(IReadOnlyList<GamePlayer> Players, IReadOnlyList<GameRaid> Raids, bool AnyRaid);

/// <summary>What goes on in the game.</summary>
public interface IFikaGame
{
    /// <summary>Null if it is not known, for example because SPT is not running.</summary>
    Task<GameView?> ReadAsync(CancellationToken ct);

    /// <summary>Shows a text to every player in the game, and returns how many got it. Never fails.</summary>
    Task<int> SayAsync(string text, CancellationToken ct);
}

/// <summary>Asks Fika who plays and which raids run (Adapter). Nothing it says is trusted, as with <see cref="FikaPlayers"/>.</summary>
public sealed class FikaGame(ManagerPaths paths, int port = SptAddress.Port) : IFikaGame, IDisposable
{
    public const int LongestText = 255; // Fika takes no more.
    private const int MostRaids = 50, LongestName = 80, Loading = 0;
    private const string Raids = "raids", Message = "sendmessage", Hideout = "Hideout";

    /// <summary>What it asks besides the questions of <see cref="FikaPlayers"/>.</summary>
    internal static readonly string[] Requests = [Raids, Message];

    private readonly FikaApi _api = new(paths, port);

    public async Task<GameView?> ReadAsync(CancellationToken ct)
    {
        try
        {
            if (_api.Key() is not { } key) return null;
            var raids = _api.AskAsync(HttpMethod.Get, Raids, key, ct);
            var who = WhoAsync(key, ct);
            await Task.WhenAll(raids, who);
            var (players, hosts) = await who;
            var all = (await raids ?? throw new JsonException()).AsArray().OfType<JsonNode>().Take(MostRaids).ToList();
            return new GameView(
                players.Where(player => !hosts.Contains(player.Id)).OrderBy(player => player.Name, StringComparer.OrdinalIgnoreCase).ToList(),
                all.Where(raid => raid["status"]?.GetValue<int>() != Loading).Select(raid => Read(raid, players, hosts)).ToList(), all.Count > 0);
        }
        catch (Exception e) when (FikaApi.IsTrouble(e, ct))
        {
            return null;
        }
    }

    public async Task<int> SayAsync(string text, CancellationToken ct)
    {
        var reached = 0;
        try
        {
            if (_api.Key() is not { } key) return 0;
            var (players, hosts) = await WhoAsync(key, ct);
            foreach (var player in players.Where(player => !hosts.Contains(player.Id)))
                try
                {
                    await _api.TellAsync(Message, key, new JsonObject { ["profileId"] = player.Id, ["message"] = text[..Math.Min(text.Length, LongestText)] }, ct);
                    reached++;
                }
                catch (Exception e) when (FikaApi.IsTrouble(e, ct))
                {
                    // This one has left. The others still get it.
                }
        }
        catch (Exception e) when (FikaApi.IsTrouble(e, ct))
        {
            // Then nobody can be reached.
        }
        return reached;
    }

    public void Dispose() => _api.Dispose();

    // Headless clients are among the players too.
    private async Task<(List<GamePlayer> Players, HashSet<string> Hosts)> WhoAsync(string key, CancellationToken ct)
    {
        var players = _api.AskAsync(HttpMethod.Get, FikaPlayers.Questions[0], key, ct);
        var headless = _api.AskAsync(HttpMethod.Get, FikaPlayers.Questions[1], key, ct);
        await Task.WhenAll(players, headless);
        return (FikaApi.Items(await players, "players").Take(FikaPlayers.MostPlayers).Select(node =>
                {
                    var (name, level, place) = FikaPlayers.Read(node);
                    return new GamePlayer(FikaPlayers.Id(node) ?? "", name, level, place);
                }).ToList(),
            FikaApi.Items(await headless, "headlessClients").Select(FikaPlayers.Id).OfType<string>().ToHashSet());
    }

    private static GameRaid Read(JsonNode raid, List<GamePlayer> players, HashSet<string> hosts)
    {
        var ids = (raid["players"] ?? throw new JsonException()).AsArray().Select(id => id?.GetValue<string>()).ToList();
        var host = raid["hostUsername"]?.GetValue<string>() ?? "";
        if (host.Length > LongestName) host = host[..LongestName];
        // The list has no map. Scavs are in it by another ID than their profile's, so the host's name helps too.
        var map = players.Where(player => ids.Contains(player.Id) || player.Name == host)
            .Select(player => player.Place).FirstOrDefault(place => place is not null and not Hideout);
        return new GameRaid($"{raid["serverGuid"]?.GetValue<string>()} {raid["timestamp"]?.GetValue<long>()}", host,
            ids.FirstOrDefault(id => id is not null && hosts.Contains(id)), map, ids.Count(id => id is null || !hosts.Contains(id)));
    }
}
