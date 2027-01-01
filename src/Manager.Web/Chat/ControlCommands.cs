using Manager.Core.Chat;
using Manager.Core.Server;
using Manager.Web.News;
using Manager.Web.Restarts;

namespace Manager.Web.Chat;

internal sealed class ServerStartCommand(IServerControl control, IServerProcess spt) : IBotCommand
{
    public CommandInfo Info { get; } = new("server start", "Starts the server", CommandAccess.Control);

    public async Task<BotAnswer> RunAsync(BotRequest request, CancellationToken ct)
    {
        if (spt.State is ServerState.Running or ServerState.Starting) return BotAnswer.Of("The server runs already");
        await control.StartAsync();
        return BotAnswer.Done("The server is starting");
    }
}

internal sealed class ServerStopCommand(IServerControl control, RaidQuestion question) : IBotCommand
{
    public CommandInfo Info { get; } = new("server stop", "Stops the server, after a question", CommandAccess.Control);

    public async Task<BotAnswer> RunAsync(BotRequest request, CancellationToken ct) => new(await question.AskAsync("Stop the server?", ct), "Stop the server", async (confirmed, _) =>
    {
        await control.StopAsync(confirmed.User.Name);
        return BotAnswer.Done("The server was stopped");
    });
}

internal sealed class ServerRestartCommand(IServerControl control, RaidQuestion question) : IBotCommand
{
    public CommandInfo Info { get; } = new("server restart", "Restarts the server now, after a question", CommandAccess.Control);

    public async Task<BotAnswer> RunAsync(BotRequest request, CancellationToken ct) => new(await question.AskAsync("Restart the server now?", ct), "Restart the server", async (confirmed, _) =>
    {
        await control.RestartAsync(confirmed.User.Name);
        return BotAnswer.Done("The server is restarting");
    });
}

internal sealed class RestartInCommand(IRestarts restarts) : IBotCommand
{
    public CommandInfo Info { get; } = new("restart-in", "Restarts the server after a countdown with warnings", CommandAccess.Control,
        new CommandOption("minutes", "How many minutes until the restart", 1, RestartService.LongestCountdown));

    public Task<BotAnswer> RunAsync(BotRequest request, CancellationToken ct)
    {
        restarts.Begin(request.Number, request.User.Name);
        return Task.FromResult(BotAnswer.Done($"The server restarts in {ChatText.Count(request.Number, "minute", "minutes")}",
            "It waits for a raid to end. /restart-cancel ends the countdown."));
    }
}

internal sealed class RestartCancelCommand(IRestarts restarts) : IBotCommand
{
    public CommandInfo Info { get; } = new("restart-cancel", "Ends the countdown to a restart", CommandAccess.Control);

    public Task<BotAnswer> RunAsync(BotRequest request, CancellationToken ct)
    {
        restarts.Cancel(request.User.Name);
        return Task.FromResult(BotAnswer.Done("The restart was canceled"));
    }
}

internal sealed class SayCommand(IFikaGame game) : IBotCommand
{
    private const int Longest = 200;

    public CommandInfo Info { get; } = new("say", "Shows a message in the game to everyone online", CommandAccess.Control, new CommandOption("text", $"Up to {Longest} characters"));

    public async Task<BotAnswer> RunAsync(BotRequest request, CancellationToken ct)
    {
        var text = request.Text?.Trim() ?? "";
        if (text.Length is 0 or > Longest) throw new RefusedException(StatusCodes.Status400BadRequest, $"Write 1 to {Longest} characters.");
        var reached = await game.SayAsync($"{ChatText.Cut(request.User.Name, 40)}: {text}", ct);
        return reached == 0 ? BotAnswer.Of("Nobody got the message", "Nobody is online, or the server is down.", ChatColor.Yellow)
            : BotAnswer.Done($"{ChatText.Count(reached, "player", "players")} got the message");
    }
}

/// <summary>What all commands for headless clients have in common (Template method).</summary>
internal abstract class HeadlessCommand(IHeadlessControl control, string verb, string description) : IBotCommand
{
    public CommandInfo Info { get; } = new("headless " + verb, description, CommandAccess.Control, new CommandOption("client", "The client's name, or a part of it"));

    protected IHeadlessControl Control => control;

    public Task<BotAnswer> RunAsync(BotRequest request, CancellationToken ct) =>
        RunAsync(Pick.One(control.Read().Clients, client => client.Settings.Name, request.Text, "headless client"));

    protected abstract Task<BotAnswer> RunAsync(HeadlessClientView client);

    protected static BotAnswer Ask(HeadlessClientView client, string verb, Func<Task<BotAnswer>> go) =>
        new(new ChatMessage($"{verb} {ChatText.Cut(client.Settings.Name, 60)}?", ChatText.Escape(client.Raid ?? "It has no raid."), ChatColor.Yellow), verb, (_, _) => go());

    protected static string Name(HeadlessClientView client) => ChatText.Cut(client.Settings.Name, 60);
}

internal sealed class HeadlessStartCommand(IHeadlessControl control) : HeadlessCommand(control, "start", "Starts a headless client")
{
    protected override async Task<BotAnswer> RunAsync(HeadlessClientView client)
    {
        await Control.StartAsync(client.Id);
        return BotAnswer.Done($"{Name(client)} is starting");
    }
}

internal sealed class HeadlessStopCommand(IHeadlessControl control) : HeadlessCommand(control, "stop", "Stops a headless client, after a question")
{
    protected override Task<BotAnswer> RunAsync(HeadlessClientView client) => Task.FromResult(Ask(client, "Stop", async () =>
    {
        await Control.StopAsync(client.Id);
        return BotAnswer.Done($"{Name(client)} was stopped");
    }));
}

internal sealed class HeadlessRestartCommand(IHeadlessControl control) : HeadlessCommand(control, "restart", "Restarts a headless client, after a question")
{
    protected override Task<BotAnswer> RunAsync(HeadlessClientView client) => Task.FromResult(Ask(client, "Restart", async () =>
    {
        await Control.StopAsync(client.Id);
        await Control.StartAsync(client.Id);
        return BotAnswer.Done($"{Name(client)} is restarting");
    }));
}

/// <summary>Says which raids and players a stop of the server would hit.</summary>
internal sealed class RaidQuestion(IFikaGame game, IServerProcess spt)
{
    public async Task<ChatMessage> AskAsync(string title, CancellationToken ct)
    {
        if (spt.State is ServerState.Stopped) return new ChatMessage(title, "The server is down already.", ChatColor.Yellow);
        var now = await game.ReadAsync(ct); // Fresh, because much depends on it.
        if (now is null) return new ChatMessage(title, "It is not known whether anyone plays.", ChatColor.Yellow);
        var raids = now.Raids.Count > 0 ? TextList.Write(now.Raids.Select(raid => $"{EventTexts.Map(raid)}, {ChatText.Plain(raid.Host, 30)}, {ChatText.Count(raid.Players, "player", "players")}"), now.Raids.Count)
            : now.AnyRaid ? "A raid is loading." : "None";
        return new ChatMessage(title, now.AnyRaid ? "Running raids end at once, and their players may lose progress." : null,
            now.AnyRaid ? ChatColor.Red : ChatColor.Yellow, [new ChatField("Raids", ChatText.Cut(raids, 1000)), StatusCard.Players(now.Players)]);
    }
}
