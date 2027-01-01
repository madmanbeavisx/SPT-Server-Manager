using System.Collections.Concurrent;
using Manager.Core.Chat;
using Manager.Web.Chat;

namespace Manager.Tests;

/// <summary>A Discord in memory with one server, two channels and two roles.</summary>
internal sealed class FakeChat : IChatPlatform
{
    public const ulong Server = 1000, Status = 2001, News = 2002, PlayerRole = 3001, AdminRole = 3002;
    public const string GoodToken = "not-a-real-token.only-for-tests.aaaaaaaaaaaaaaaaaaaaaaaa";

    private IChatHandler? _handler;
    private ulong _last = 9000;

    public ChatState State { get; set; }
    public ulong? BotId { get; private set; }
    public int Session { get; set; }
    public string? RefusedToken { get; set; }

    /// <summary>What every call fails with while it is set.</summary>
    public ChatException? Trouble { get; set; }

    public List<ChatChannel> Channels { get; } = [new(Status, "status", []), new(News, "news", [])];
    public IReadOnlyList<ChatServer> Servers => State != ChatState.Connected ? [] : [new(Server, "Test", Channels.ToList(), [new(PlayerRole, "Players"), new(AdminRole, "Admins")])];

    public int Connects { get; private set; }
    public List<IReadOnlyList<CommandInfo>> Registered { get; } = [];
    public List<string> Names { get; } = [];
    public ConcurrentDictionary<ulong, (ulong Channel, ChatMessage Message)> Messages { get; } = new();
    public List<ulong> Pinned { get; } = [];
    public int Edits { get; private set; }
    public List<(ulong Channel, IReadOnlyList<ulong> Users, ChatMessage Message)> Pings { get; } = [];

    public Task ConnectAsync(string token, IChatHandler handler, CancellationToken ct)
    {
        Connects++;
        _handler = handler;
        State = token == RefusedToken ? ChatState.TokenRefused : ChatState.Connected;
        BotId = 77;
        Session++;
        return Task.CompletedTask;
    }

    public Task DisconnectAsync()
    {
        State = ChatState.Off;
        return Task.CompletedTask;
    }

    public Task RegisterAsync(ulong server, IReadOnlyList<CommandInfo> commands, CancellationToken ct) => Do(() => Registered.Add(commands));

    public Task RenameAsync(ulong channel, string name, CancellationToken ct) => Do(() =>
    {
        Names.Add(name);
        var at = Channels.FindIndex(c => c.Id == channel);
        Channels[at] = Channels[at] with { Name = name };
    });

    public async Task<ulong> PostAsync(ulong channel, ChatMessage message, CancellationToken ct)
    {
        var id = ++_last;
        await Do(() => Messages[id] = (channel, message));
        return id;
    }

    public Task EditAsync(ulong channel, ulong id, ChatMessage message, CancellationToken ct) => Do(() =>
    {
        if (!Messages.ContainsKey(id)) throw new ChatException(ChatTrouble.Gone, "Gone.");
        Messages[id] = (channel, message);
        Edits++;
    });

    public Task PingAsync(ulong channel, IReadOnlyList<ulong> users, ChatMessage message, CancellationToken ct) => Do(() => Pings.Add((channel, users, message)));

    public Task PinAsync(ulong channel, ulong id, CancellationToken ct) => Do(() => Pinned.Add(id));

    public List<string> TitlesIn(ulong channel) => Messages.OrderBy(m => m.Key).Where(m => m.Value.Channel == channel).Select(m => m.Value.Message.Title).ToList();

    private Task Do(Action action)
    {
        if (Trouble is { } trouble) return Task.FromException(trouble);
        try
        {
            action();
            return Task.CompletedTask;
        }
        catch (ChatException e)
        {
            return Task.FromException(e);
        }
    }

    public Task<ChatReply> AskAsync(string command, string? text = null, int number = 0, ulong[]? roles = null, ulong user = 1, ulong server = Server, ulong channel = News) =>
        _handler!.RunAsync(server, command, new BotRequest(new ChatUser(user, "Al*ex", roles ?? []), text, number, channel), default);

    public Task<ChatReply> PressAsync(string button, ulong[]? roles = null, ulong user = 1) =>
        _handler!.PressAsync(Server, button, new BotRequest(new ChatUser(user, "Al*ex", roles ?? [])), default);
}
