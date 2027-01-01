using Manager.Core.Mods;
using Manager.Core.Server;
using Manager.Core.Watching;

namespace Manager.Core.Chat;

/// <summary>Turns events into announcements.</summary>
public sealed class EventTexts(Changelogs changelogs)
{
    private const int MostNotes = 3, MostMods = 25, LongestField = 1024, LongestList = 2400; // Discord takes 6000 in all.

    public static NewsKind KindOf(ServerEvent news) => news switch
    {
        RaidStarted or RaidEnded => NewsKind.Raids,
        ModsChanged => NewsKind.Mods,
        UpdatesFound => NewsKind.Updates,
        RestartComing or RestartWaits or RestartCanceled or RestartFailed => NewsKind.Restarts,
        _ => NewsKind.Server,
    };

    public async Task<ChatMessage> WriteAsync(ServerEvent news, CancellationToken ct) => news switch
    {
        ServerUp => new("🟢 The server is up", null, ChatColor.Green),
        ServerStopped stopped => new("🔴 The server was stopped", By(stopped.By), ChatColor.Red),
        ServerRestarting restarting => new("🟡 The server is restarting", By(restarting.By), ChatColor.Yellow),
        ServerCrashed => new("🔴 The server stopped unexpectedly", null, ChatColor.Red),
        RaidStarted { Raid: var raid } => new($"Raid started: {Map(raid)}", Who(raid), ChatColor.Blue),
        RaidEnded { Raid: var raid, Length: var length } =>
            new($"Raid ended: {Map(raid)}", $"{Who(raid)}\nLength: {Long(length)}", ChatColor.Blue),
        ModsChanged { Mods: var mods } => await ModsAsync("Mods changed", mods, ct),
        UpdatesFound { Mods: var mods } => await ModsAsync(mods.Count == 1 ? "There is an update for a mod" : "There are updates for mods", mods, ct),
        RestartComing coming => new($"🟡 The server restarts in {ChatText.Count(coming.Minutes, "minute", "minutes")}", By(coming.By), ChatColor.Yellow),
        RestartWaits waits => new("The restart waits for a raid to end", $"It waits at most {ChatText.Count(waits.Minutes, "minute", "minutes")}.", ChatColor.Yellow),
        RestartCanceled canceled => new("The restart was canceled", By(canceled.By), ChatColor.Green),
        RestartFailed failed => new("The server could not be restarted", ChatText.Plain(failed.Reason, 300), ChatColor.Red),
        _ => throw new ArgumentOutOfRangeException(nameof(news)),
    };

    public static string Map(GameRaid raid) => raid.Map ?? "unknown map";

    public static string Long(TimeSpan length)
    {
        var minutes = (int)Math.Round(length.TotalMinutes);
        return minutes < 1 ? "less than a minute" : minutes < 60 ? ChatText.Count(minutes, "minute", "minutes")
            : $"{ChatText.Count(minutes / 60, "hour", "hours")} {ChatText.Count(minutes % 60, "minute", "minutes")}";
    }

    private static string Who(GameRaid raid) => $"Host: {ChatText.Plain(raid.Host)}\n{ChatText.Count(raid.Players, "player", "players")}";

    private static string? By(string? by) => by is null ? null : "By " + ChatText.Plain(by);

    private async Task<ChatMessage> ModsAsync(string title, IReadOnlyList<ModNews> mods, CancellationToken ct)
    {
        var length = 0;
        var lines = mods.Take(MostMods).Select(Line).TakeWhile(line => (length += line.Length + 1) <= LongestList).ToList();
        if (mods.Count > lines.Count) lines.Add($"and {mods.Count - lines.Count} more");
        var fields = new List<ChatField>();
        foreach (var mod in mods.Where(mod => mod.From is not null && mod.To is not null).Take(MostNotes))
            if (await changelogs.ReadAsync(mod.Mod, mod.From, mod.To, ct) is { } notes)
                fields.Add(new ChatField($"What is new in {ChatText.Cut(mod.Name, ChatText.LongestName)}", ChatText.Cut(notes, LongestField)));
        return new ChatMessage(title, string.Join('\n', lines), ChatColor.Blue, fields);
    }

    private static string Line(ModNews mod)
    {
        var name = ModPage.Of(mod.Mod) is { } page ? $"[{ChatText.Plain(mod.Name)}]({page})" : ChatText.Plain(mod.Name);
        return (mod.From, mod.To) switch
        {
            (null, { } to) => $"• Added: {name} {ChatText.Plain(to)}",
            (_, null) => $"• Removed: {name}",
            ({ } from, { } to) => $"• {name}: {ChatText.Plain(from)} → {ChatText.Plain(to)}",
        };
    }
}
