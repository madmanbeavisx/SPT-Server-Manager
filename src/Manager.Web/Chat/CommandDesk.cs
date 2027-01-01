using Manager.Core.Chat;

namespace Manager.Web.Chat;

/// <summary>Takes what people ask, has it done and turns every outcome into an answer (Front controller).</summary>
internal sealed class CommandDesk(IEnumerable<IBotCommand> commands, BotStore store, UserText text, TimeProvider time, ILogger<CommandDesk> log) : IChatHandler
{
    private static readonly TimeSpan ButtonLife = TimeSpan.FromSeconds(60);
    private const int MostButtons = 100;

    private readonly Dictionary<string, IBotCommand> _commands =
        commands.Select(command => (IBotCommand)new RoleCheck(command, store)).ToDictionary(command => command.Info.Name);
    private readonly Lock _lock = new();
    private readonly Dictionary<string, Waiting> _waiting = [];

    public IReadOnlyList<CommandInfo> Commands => _commands.Values.Select(command => command.Info).ToList();

    public Task<ChatReply> RunAsync(ulong server, string command, BotRequest request, CancellationToken ct) => AnswerAsync(server, request, command, async () =>
        await (_commands.GetValueOrDefault(command) ?? throw new RefusedException(StatusCodes.Status404NotFound, "There is no such command.")).RunAsync(request, ct));

    public Task<ChatReply> PressAsync(ulong server, string button, BotRequest request, CancellationToken ct) =>
        AnswerAsync(server, request, "a button", () => Take(button, request.User)(request, ct));

    private async Task<ChatReply> AnswerAsync(ulong server, BotRequest request, string what, Func<Task<BotAnswer>> work)
    {
        try
        {
            if (server != store.Settings.Server) throw new RefusedException(StatusCodes.Status403Forbidden, "This bot works for another Discord server.");
            var answer = await work();
            return answer.OnYes is null ? new ChatReply(answer.Message) : new ChatReply(answer.Message, Keep(request.User, answer.OnYes), answer.YesText);
        }
        catch (Exception e)
        {
            var (code, reason) = text.Describe(e);
            if (code == StatusCodes.Status500InternalServerError) log.LogError(e, "A Discord command failed: {What}", what);
            return new ChatReply(new ChatMessage("This did not work", ChatText.Escape(ChatText.Cut(reason, 1000)), ChatColor.Red));
        }
    }

    private string Keep(ChatUser user, Func<BotRequest, CancellationToken, Task<BotAnswer>> go)
    {
        var id = Guid.NewGuid().ToString("N");
        lock (_lock)
        {
            var now = time.GetUtcNow();
            foreach (var old in _waiting.Where(waiting => waiting.Value.Until <= now).Select(waiting => waiting.Key).ToList()) _waiting.Remove(old);
            if (_waiting.Count >= MostButtons) throw RefusedException.Conflict("Too many questions are open. Try again in a minute.");
            _waiting[id] = new Waiting(user.Id, now + ButtonLife, go);
        }
        return id;
    }

    // Once only, however often it is pressed.
    private Func<BotRequest, CancellationToken, Task<BotAnswer>> Take(string id, ChatUser user)
    {
        lock (_lock)
        {
            if (!_waiting.TryGetValue(id, out var waiting) || waiting.Until <= time.GetUtcNow())
                throw new RefusedException(StatusCodes.Status404NotFound, "This is too old to confirm. Use the command again.");
            if (waiting.User != user.Id) throw new RefusedException(StatusCodes.Status403Forbidden, "Only the person who asked can confirm this.");
            _waiting.Remove(id);
            return waiting.Go;
        }
    }

    private sealed record Waiting(ulong User, DateTimeOffset Until, Func<BotRequest, CancellationToken, Task<BotAnswer>> Go);
}
