using Manager.Core.Players;

namespace Manager.Core.Chat;

/// <summary>Writes the list of the best players.</summary>
public static class Leaderboard
{
    private const int Most = 20;

    public static ChatMessage Write(IReadOnlyList<PlayerRecord> players)
    {
        var ranked = players.Where(player => player.Raids > 0)
            .OrderByDescending(player => player.Prestige).ThenByDescending(player => player.Level).ThenByDescending(player => player.Experience)
            .ThenBy(player => player.Name, StringComparer.OrdinalIgnoreCase).ToList();
        var lines = ranked.Take(Most).Select((player, place) => $"**{place + 1}.** {Line(player)}").ToList();
        if (ranked.Count > Most) lines.Add($"and {ranked.Count - Most} more");
        return new ChatMessage("Leaderboard", lines.Count == 0 ? "Nobody has finished a raid yet." : string.Join('\n', lines), ChatColor.Blue);
    }

    private static string Line(PlayerRecord player) =>
        $"{ChatText.Plain(player.Name, 30)}{(player.Prestige > 0 ? $", prestige {player.Prestige}" : "")}, level {player.Level}: "
        + $"{ChatText.Count(player.Raids, "raid", "raids")}, {Math.Min(100, (int)Math.Round(100.0 * player.Survived / player.Raids))}% survived, {ChatText.Count(player.Kills, "kill", "kills")}";
}
