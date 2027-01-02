using Manager.Core.Chat;
using Manager.Core.Mods;
using Manager.Core.Packs;
using Manager.Core.Players;
using Manager.Core.Server;
using Manager.Web.News;

namespace Manager.Web.Chat;

internal sealed class StatusCommand(FactReader facts) : IBotCommand
{
    public CommandInfo Info { get; } = new("status", "Shows whether the server is up");
    public Task<BotAnswer> RunAsync(BotRequest request, CancellationToken ct) => Task.FromResult(new BotAnswer(StatusCard.Write(facts.Read())));
}

internal sealed class PlayersCommand(GameWatch watch) : IBotCommand
{
    private const int Most = 50;

    public CommandInfo Info { get; } = new("players", "Shows who is online");

    public Task<BotAnswer> RunAsync(BotRequest request, CancellationToken ct)
    {
        var players = watch.Game?.Players;
        return Task.FromResult(BotAnswer.Of(players is { Count: > 0 } ? $"{ChatText.Count(players.Count, "player", "players")} online" : "Players", players switch
        {
            null => "It is not known who is online. The server may be down.",
            [] => "Nobody is online.",
            _ => TextList.Write(players.Take(Most).Select(player => $"{ChatText.Plain(player.Name, 30)}, level {player.Level}" + (player.Place is { } place ? $", {place}" : "")), players.Count),
        }));
    }
}

internal sealed class RaidsCommand(GameWatch watch) : IBotCommand
{
    public CommandInfo Info { get; } = new("raids", "Shows the running raids");

    public Task<BotAnswer> RunAsync(BotRequest request, CancellationToken ct)
    {
        var raids = watch.Raids;
        return Task.FromResult(BotAnswer.Of("Raids", watch.Game is null ? "It is not known whether raids run. The server may be down."
            : raids.Count == 0 ? "No raid is running." : TextList.Write(raids.Select(StatusCard.Raid), raids.Count)));
    }
}

internal sealed class ModsCommand(IModStore store) : IBotCommand
{
    public CommandInfo Info { get; } = new("mods", "Lists the mods on the server");

    public Task<BotAnswer> RunAsync(BotRequest request, CancellationToken ct)
    {
        var mods = store.Load().OrderBy(mod => mod.Name, StringComparer.OrdinalIgnoreCase).ToList();
        return Task.FromResult(BotAnswer.Of(ChatText.Count(mods.Count, "mod", "mods"),
            mods.Count == 0 ? "No mods are installed." : TextList.Write(mods.Select(mod => $"{ModLink.To(mod)} {ChatText.Plain(mod.Version)}"), mods.Count)));
    }
}

internal sealed class UpdatesCommand(IInstalledList list) : IBotCommand
{
    public CommandInfo Info { get; } = new("updates", "Lists the mods that have an update");

    public async Task<BotAnswer> RunAsync(BotRequest request, CancellationToken ct)
    {
        var installed = await list.GetAsync();
        var news = installed.Mods.Where(mod => mod.Update is not null).ToList();
        var text = news.Count == 0 ? installed.UpdatesError is null ? "All mods are up to date." : ""
            : TextList.Write(news.Select(mod => $"{ChatText.Plain(mod.Name)}: {ChatText.Plain(mod.Version)} → {ChatText.Plain(mod.Update!)}"), news.Count);
        if (installed.UpdatesError is { } error) text += "\n" + ChatText.Escape(error);
        if (installed.ForgeNote is { } note) text += "\n" + ChatText.Escape(note);
        if (installed.UpdatesChecked is { } at) text += "\nChecked " + ChatText.Ago(at);
        return BotAnswer.Of("Mod updates", text.Trim());
    }
}

internal sealed class ChangelogCommand(IModStore store, IInstalledList list, Changelogs changelogs) : IBotCommand
{
    public CommandInfo Info { get; } = new("changelog", "Shows what is new in a mod", Option: new CommandOption("mod", "The mod's name, or a part of it"));

    public async Task<BotAnswer> RunAsync(BotRequest request, CancellationToken ct)
    {
        var mod = Pick.One(store.Load(), mod => mod.Name, request.Text, "mod");
        var update = (await list.GetAsync()).Mods.FirstOrDefault(row => row.Ids.Contains(mod.ModId))?.Update;
        var notes = update is null ? await changelogs.ReadAsync(mod, null, mod.Version, ct) : await changelogs.ReadAsync(mod, mod.Version, update, ct);
        return BotAnswer.Of(ChatText.Cut(mod.Name, ChatText.LongestName),
            $"{ModLink.To(mod)}, installed: {ChatText.Plain(mod.Version)}" + (update is null ? "" : $", update: {ChatText.Plain(update)}")
            + "\n\n" + (notes ?? "There is no changelog for this version."));
    }
}

internal sealed class QueueCommand(ModQueue queue) : IBotCommand
{
    public CommandInfo Info { get; } = new("queue", "Lists the mod changes that wait for a restart");

    public Task<BotAnswer> RunAsync(BotRequest request, CancellationToken ct)
    {
        var entries = queue.Pending();
        return Task.FromResult(BotAnswer.Of("Queue", entries.Count == 0 ? "No changes are waiting." : TextList.Write(entries.Select(entry =>
            (entry.Repairs ? "Get what it needs: " : entry.Kind switch { ChangeKind.Install => "Install: ", ChangeKind.Update => "Update: ", _ => "Remove: " })
            + ChatText.Plain(entry.Name) + (entry.Version is { } version && entry.Kind != ChangeKind.Remove ? " " + ChatText.Plain(version) : "")), entries.Count)));
    }
}

internal sealed class LeaderboardCommand(IPlayerRecords records, BotStore store) : IBotCommand
{
    public CommandInfo Info { get; } = new("leaderboard", "Shows the best players on this server");

    public Task<BotAnswer> RunAsync(BotRequest request, CancellationToken ct) =>
        Task.FromResult(new BotAnswer(Leaderboard.Write(records.All().Where(player => !store.Settings.Hidden.Contains(player.Id)).ToList())));
}

internal sealed class NotifyCommand(WaitList waits, Readiness readiness, IChatPlatform platform, TimeProvider time) : IBotCommand
{
    private static readonly ChatRight[] Needed = [ChatRight.View, ChatRight.Send, ChatRight.Embed];

    public CommandInfo Info { get; } = new("notify", "Pings you once when something is ready", Personal: true, Option: new CommandOption("when", "What you wait for", Choices:
    [
        new("server", "The server is up"), new("headless", "A headless client is free"), new("nothing", "Nothing, do not ping me any more"),
    ]));

    public Task<BotAnswer> RunAsync(BotRequest request, CancellationToken ct) => Task.FromResult(request.Text switch
    {
        "server" => Wait(WaitKind.Server, request, "The server is up already", "the server is up"),
        "headless" => Wait(WaitKind.Headless, request, "A headless client is free already", "a headless client is free"),
        "nothing" => waits.Take(wait => wait.User == request.User.Id).Count > 0 ? BotAnswer.Done("You will not be pinged") : BotAnswer.Of("You were not waiting for anything"),
        _ => throw new RefusedException(StatusCodes.Status400BadRequest, "Choose what to wait for."),
    });

    private BotAnswer Wait(WaitKind kind, BotRequest request, string already, string when)
    {
        if (readiness.Of(kind) is not { } ready) throw RefusedException.Conflict("This server has no headless clients.");
        if (ready) return BotAnswer.Done(already);
        // Only known text channels, so not threads.
        if (platform.Servers.SelectMany(server => server.Channels).FirstOrDefault(channel => channel.Id == request.Channel) is not { } here || here.Lacks.Intersect(Needed).Any())
            throw RefusedException.Conflict("The bot cannot write in this channel. Ask again in one where it can.");
        waits.Add(new Wait(request.User.Id, request.Channel, kind, time.GetUtcNow()));
        return BotAnswer.Done("You will be pinged here", $"Once, when {when}, within the next 7 days. To end this, use /notify again and choose Nothing.");
    }
}

/// <summary>Only for the person who asks, as it has the server's address and the secret link to the player pack.</summary>
internal sealed class JoinCommand(BotStore store, ManagerSettings settings, IStatusReader status, IPlayerPack pack) : IBotCommand
{
    public CommandInfo Info { get; } = new("join", "Shows how to play on this server", CommandAccess.Players);

    public Task<BotAnswer> RunAsync(BotRequest request, CancellationToken ct)
    {
        var versions = status.Read();
        var fields = new List<ChatField>
        {
            new("Versions", $"SPT {ChatText.Plain(versions.SptVersion)}" + (versions.FikaVersion is { } fika ? $", Fika {ChatText.Plain(fika)}" : "")),
            new("Server address", settings.BackendIp is { Length: > 0 } ip ? $"`https://{ip}:{SptAddress.Port}`" : "Ask the admin. It is not set in the panel."),
            new("Player pack", store.Settings.Address is { } address ? $"{address}/pack/{pack.Code}\nThis link is only for you. Do not share it."
                : "Ask the admin. The panel's address is not set."),
        };
        return Task.FromResult(new BotAnswer(new ChatMessage("How to join", null, ChatColor.Blue, fields)));
    }
}

/// <summary>Writes lists that Discord accepts.</summary>
internal static class TextList
{
    private const int Longest = 3500;

    /// <param name="count">How many there are in all.</param>
    public static string Write(IEnumerable<string> lines, int count)
    {
        var length = 0;
        var shown = lines.Select(line => "• " + line).TakeWhile(line => (length += line.Length + 1) <= Longest).ToList();
        return string.Join('\n', shown) + (shown.Count < count ? $"\nand {count - shown.Count} more" : "");
    }
}

internal static class ModLink
{
    public static string To(InstalledMod mod) => ModPage.Of(mod) is { } page ? $"[{ChatText.Plain(mod.Name)}]({page})" : ChatText.Plain(mod.Name);
}

internal static class Pick
{
    /// <summary>The one whose name is <paramref name="wanted"/>, or the only one that has it in its name.</summary>
    public static T One<T>(IEnumerable<T> all, Func<T, string> nameOf, string? wanted, string kind)
    {
        wanted = wanted?.Trim() ?? "";
        var found = all.Where(item => nameOf(item).Contains(wanted, StringComparison.OrdinalIgnoreCase)).ToList();
        var exact = found.Where(item => nameOf(item).Equals(wanted, StringComparison.OrdinalIgnoreCase)).ToList();
        if (exact.Count == 1 || found.Count == 1) return exact.Count == 1 ? exact[0] : found[0];
        throw new RefusedException(StatusCodes.Status404NotFound, found.Count == 0 ? $"There is no {kind} with this name."
            : $"Several have this in their name: {string.Join(", ", found.Take(10).Select(nameOf))}{(found.Count > 10 ? " and more" : "")}.");
    }
}
