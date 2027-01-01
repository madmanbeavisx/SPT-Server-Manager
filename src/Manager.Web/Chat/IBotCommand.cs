using Manager.Core.Chat;

namespace Manager.Web.Chat;

internal enum CommandAccess { Everyone, Players, Control }

/// <param name="Least">Set for a whole number.</param>
internal sealed record CommandOption(string Name, string Description, int? Least = null, int? Most = null);

/// <param name="Name">What is typed after the slash, such as "server stop".</param>
internal sealed record CommandInfo(string Name, string Description, CommandAccess Access = CommandAccess.Everyone, CommandOption? Option = null)
{
    /// <summary>Whether only the person who asks sees the answer.</summary>
    public bool IsPrivate => Access != CommandAccess.Everyone;
}

/// <param name="OnYes">Done only after the person has pressed a button. The request then has the roles of that moment.</param>
internal sealed record BotAnswer(ChatMessage Message, string? YesText = null, Func<BotRequest, CancellationToken, Task<BotAnswer>>? OnYes = null)
{
    public static BotAnswer Of(string title, string? text = null, ChatColor color = ChatColor.Blue) => new(new ChatMessage(title, text, color));
    public static BotAnswer Done(string title, string? text = null) => Of(title, text, ChatColor.Green);
}

/// <summary>Something people can ask the bot for (Command). Errors are thrown as everywhere, and told to the person.</summary>
internal interface IBotCommand
{
    CommandInfo Info { get; }
    Task<BotAnswer> RunAsync(BotRequest request, CancellationToken ct);
}

/// <summary>Lets only people with the right role use a command (Decorator). With no role chosen, nobody may.</summary>
internal sealed class RoleCheck(IBotCommand command, BotStore store) : IBotCommand
{
    public CommandInfo Info => command.Info;

    public async Task<BotAnswer> RunAsync(BotRequest request, CancellationToken ct)
    {
        Check(request.User);
        return Guard(await command.RunAsync(request, ct));
    }

    // The role may be gone by the time the button is pressed.
    private BotAnswer Guard(BotAnswer answer) => answer.OnYes is not { } go ? answer : answer with
    {
        OnYes = async (request, ct) =>
        {
            Check(request.User);
            return Guard(await go(request, ct));
        },
    };

    private void Check(ChatUser user)
    {
        var settings = store.Settings;
        var allowed = Info.Access switch
        {
            CommandAccess.Everyone => true,
            CommandAccess.Players => user.Roles.Any(role => settings.PlayerRoles.Contains(role) || settings.ControlRoles.Contains(role)),
            _ => user.Roles.Any(settings.ControlRoles.Contains),
        };
        if (!allowed) throw new RefusedException(StatusCodes.Status403Forbidden, "You do not have a role that may use this command.");
    }
}
