using Manager.Core.Chat;

namespace Manager.Web.Chat;

/// <summary>What the bot must be allowed to do in a channel.</summary>
internal enum ChatRight { View, Send, Embed, History, Pin, Manage }

/// <param name="Lacks">What the bot may not do there.</param>
internal sealed record ChatChannel(ulong Id, string Name, IReadOnlyList<ChatRight> Lacks);

internal sealed record ChatRole(ulong Id, string Name);
internal sealed record ChatServer(ulong Id, string Name, IReadOnlyList<ChatChannel> Channels, IReadOnlyList<ChatRole> Roles);

/// <param name="Roles">As they are at this moment.</param>
internal sealed record ChatUser(ulong Id, string Name, IReadOnlyCollection<ulong> Roles);

/// <param name="Text">What was typed after the command, if it takes a text.</param>
/// <param name="Number">The same for a command that takes a number.</param>
/// <param name="Channel">Where it was asked.</param>
internal sealed record BotRequest(ChatUser User, string? Text = null, int Number = 0, ulong Channel = 0);

/// <param name="Button">What a press of the button is known by, or null without a button.</param>
internal sealed record ChatReply(ChatMessage Message, string? Button = null, string? ButtonText = null);

internal enum ChatState { Off, Connecting, Connected, TokenRefused }

internal enum ChatTrouble { Gone, NotAllowed, TooOften, Other }

/// <summary>Discord did not do what was asked. The message is for the user.</summary>
internal sealed class ChatException(ChatTrouble trouble, string message) : Exception(message)
{
    public ChatTrouble Trouble => trouble;
}

/// <summary>Answers what people ask the bot. It never fails.</summary>
internal interface IChatHandler
{
    IReadOnlyList<CommandInfo> Commands { get; }
    Task<ChatReply> RunAsync(ulong server, string command, BotRequest request, CancellationToken ct);
    Task<ChatReply> PressAsync(ulong server, string button, BotRequest request, CancellationToken ct);
}

/// <summary>A service to chat on. It hides Discord's library, so that nothing else knows it (Adapter).</summary>
internal interface IChatPlatform
{
    ChatState State { get; }

    /// <summary>The bot's own ID, or null before it was ever connected.</summary>
    ulong? BotId { get; }

    /// <summary>Changes with every new connection, which knows nothing of the one before.</summary>
    int Session { get; }

    /// <summary>Those the bot is in, while it is connected.</summary>
    IReadOnlyList<ChatServer> Servers { get; }

    /// <summary>Begins to connect, and keeps the connection until <see cref="DisconnectAsync"/>. Never fails.</summary>
    Task ConnectAsync(string token, IChatHandler handler, CancellationToken ct);

    Task DisconnectAsync();

    // These throw a ChatException.
    Task RegisterAsync(ulong server, IReadOnlyList<CommandInfo> commands, CancellationToken ct);
    Task RenameAsync(ulong channel, string name, CancellationToken ct);
    Task<ulong> PostAsync(ulong channel, ChatMessage message, CancellationToken ct);

    /// <summary>Posts a message that notifies these people. No other message does.</summary>
    Task PingAsync(ulong channel, IReadOnlyList<ulong> users, ChatMessage message, CancellationToken ct);

    Task EditAsync(ulong channel, ulong id, ChatMessage message, CancellationToken ct);
    Task PinAsync(ulong channel, ulong id, CancellationToken ct);
}
