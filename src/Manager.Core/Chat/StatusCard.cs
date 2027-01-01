using Manager.Core.Restarts;
using Manager.Core.Server;

namespace Manager.Core.Chat;

/// <summary>Everything that the status message shows.</summary>
/// <param name="Game">Null if it is not known.</param>
/// <param name="Raids">The raids that run, and since when.</param>
/// <param name="Headless">How many headless clients wait for a raid and how many have one, or null if there are none.</param>
public sealed record ServerFacts(
    DateTimeOffset Now, ServerState State, DateTimeOffset? Since, string Spt, string? Fika, IReadOnlyList<GamePlayer>? Game,
    IReadOnlyList<(GameRaid Raid, DateTimeOffset Since)> Raids, (int Free, int Busy)? Headless, RestartView? Restart);

/// <summary>Writes the status message.</summary>
public static class StatusCard
{
    private const int MostNames = 30, MostRaids = 10;

    public static ChatMessage Write(ServerFacts facts)
    {
        var (title, color) = facts.State switch
        {
            ServerState.Running => ("🟢 The server is up", ChatColor.Green),
            ServerState.Starting => ("🟡 The server is starting", ChatColor.Yellow),
            ServerState.Stopping => ("🟡 The server is stopping", ChatColor.Yellow),
            _ => ("🔴 The server is down", ChatColor.Red),
        };
        var fields = new List<ChatField>();
        if (facts.State == ServerState.Running)
        {
            if (facts.Since is { } since) fields.Add(new("Up since", ChatText.Time(since)));
            fields.Add(Players(facts.Game));
            fields.Add(new("Raids", facts.Raids.Count == 0 ? "None" : string.Join('\n', facts.Raids.Take(MostRaids).Select(Raid))));
            if (facts.Headless is var (free, busy)) fields.Add(new("Headless clients", $"{free} free, {busy} in a raid"));
        }
        if (facts.Restart is { } restart)
            fields.Add(new(restart.Counting ? "Restart" : "Next restart", restart.Waits ? "As soon as the raid has ended" : $"{ChatText.Time(restart.At)} ({ChatText.Ago(restart.At)})"));
        fields.Add(new("Last checked", ChatText.Ago(facts.Now)));
        return new ChatMessage(title, $"SPT {ChatText.Plain(facts.Spt)}" + (facts.Fika is { } fika ? $", Fika {ChatText.Plain(fika)}" : ""), color, fields);
    }

    public static ChatField Players(IReadOnlyList<GamePlayer>? players) => players switch
    {
        null => new("Players", "Not known"),
        [] => new("Players", "Nobody"),
        _ => new($"Players ({players.Count})", ChatText.Cut(
            string.Join(", ", players.Take(MostNames).Select(player => ChatText.Plain(player.Name, 20)))
            + (players.Count > MostNames ? $" and {players.Count - MostNames} more" : ""), 1000)),
    };

    public static string Raid((GameRaid Raid, DateTimeOffset Since) running) =>
        $"{EventTexts.Map(running.Raid)}, {ChatText.Plain(running.Raid.Host, 30)}, {ChatText.Count(running.Raid.Players, "player", "players")}, started {ChatText.Ago(running.Since)}";
}
