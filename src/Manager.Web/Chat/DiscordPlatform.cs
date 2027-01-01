using System.Net;
using Discord;
using Discord.Net;
using Discord.WebSocket;
using Manager.Core.Chat;

namespace Manager.Web.Chat;

/// <summary>Chats on Discord, with Discord.Net (Adapter). It makes lost connections again by itself.</summary>
internal sealed class DiscordPlatform(ILogger<DiscordPlatform> log) : IChatPlatform, IAsyncDisposable
{
    private const int WrongToken = 4004; // Discord's own code for closing the connection.

    private readonly CancellationTokenSource _end = new();
    private volatile DiscordSocketClient? _client;
    private volatile IChatHandler? _handler;
    private volatile int _state = (int)ChatState.Off;
    private volatile int _session;
    private ulong _botId;

    public ChatState State => (ChatState)_state;
    public int Session => _session;
    public ulong? BotId => Interlocked.Read(ref _botId) is var id and not 0 ? id : null;

    public IReadOnlyList<ChatServer> Servers => State != ChatState.Connected || _client is not { } client ? [] : client.Guilds
        .OrderBy(guild => guild.Name, StringComparer.OrdinalIgnoreCase).Select(Read).ToList();

    public async Task ConnectAsync(string token, IChatHandler handler, CancellationToken ct)
    {
        await DisconnectAsync();
        (_handler, _state) = (handler, (int)ChatState.Connecting);
        var client = _client = new DiscordSocketClient(new DiscordSocketConfig
        {
            GatewayIntents = GatewayIntents.Guilds, // No messages and no list of members.
            LogLevel = LogSeverity.Warning,
            MessageCacheSize = 0,
        });
        client.Log += message =>
        {
            // Without the error itself, whose text may hold an address with a secret.
            log.LogWarning("Discord: {Source}: {Kind}", message.Source, message.Exception?.GetType().Name ?? "a warning");
            return Task.CompletedTask;
        };
        var wasReady = false;
        client.Ready += () =>
        {
            wasReady = true;
            if (client != _client) return Task.CompletedTask;
            Interlocked.Exchange(ref _botId, client.CurrentUser.Id);
            _session++;
            _state = (int)ChatState.Connected;
            return Task.CompletedTask;
        };
        client.Connected += () =>
        {
            // A connection that only goes on is not ready again.
            if (client == _client && wasReady) _state = (int)ChatState.Connected;
            return Task.CompletedTask;
        };
        client.Disconnected += error =>
        {
            if (client != _client || State == ChatState.TokenRefused) return Task.CompletedTask;
            if (!IsRefusal(error))
            {
                _state = (int)ChatState.Connecting;
                return Task.CompletedTask;
            }
            _state = (int)ChatState.TokenRefused;
            _ = Task.Run(() => CloseAsync(client)); // So that it is not tried again.
            return Task.CompletedTask;
        };
        client.SlashCommandExecuted += command => InBackground(() => RunAsync(command));
        client.ButtonExecuted += button => InBackground(() => PressAsync(button));
        try
        {
            await client.LoginAsync(TokenType.Bot, token).WaitAsync(TimeSpan.FromSeconds(30), ct);
            await client.StartAsync();
        }
        catch (Exception e)
        {
            // The error's text may hold the token.
            log.LogWarning("The Discord bot could not sign in: {Kind}", e.GetType().Name);
            _client = null;
            _state = (int)(IsRefusal(e) || e is ArgumentException ? ChatState.TokenRefused : ChatState.Off);
            await CloseAsync(client);
        }
    }

    public async Task DisconnectAsync()
    {
        var client = _client;
        (_client, _state) = (null, (int)ChatState.Off);
        if (client is not null) await CloseAsync(client);
    }

    public async ValueTask DisposeAsync()
    {
        await _end.CancelAsync();
        await DisconnectAsync();
    }

    public Task RegisterAsync(ulong server, IReadOnlyList<CommandInfo> commands, CancellationToken ct) => AskAsync(ct, async options =>
    {
        var guild = _client?.GetGuild(server) ?? throw new ChatException(ChatTrouble.Gone, "The bot is not in this Discord server.");
        await guild.BulkOverwriteApplicationCommandAsync(Build(commands), options);
    });

    public Task RenameAsync(ulong channel, string name, CancellationToken ct) => AskAsync(ct, options =>
    {
        options.RetryMode = RetryMode.AlwaysFail; // Waiting could take ten minutes, and the name be wrong by then.
        return Channel(channel).ModifyAsync(properties => properties.Name = name, options);
    });

    public async Task<ulong> PostAsync(ulong channel, ChatMessage message, CancellationToken ct)
    {
        ulong id = 0;
        await AskAsync(ct, async options => id = (await Channel(channel).SendMessageAsync(
            embed: Embed(message), allowedMentions: AllowedMentions.None, options: options)).Id);
        return id;
    }

    public Task PingAsync(ulong channel, IReadOnlyList<ulong> users, ChatMessage message, CancellationToken ct) => AskAsync(ct, options =>
        Channel(channel).SendMessageAsync(string.Join(' ', users.Select(MentionUtils.MentionUser)), embed: Embed(message),
            allowedMentions: new AllowedMentions { UserIds = users.ToList() }, options: options));

    public Task EditAsync(ulong channel, ulong id, ChatMessage message, CancellationToken ct) => AskAsync(ct, options =>
        Channel(channel).ModifyMessageAsync(id, properties => properties.Embed = Embed(message), options));

    public Task PinAsync(ulong channel, ulong id, CancellationToken ct) => AskAsync(ct, async options =>
    {
        if (await Channel(channel).GetMessageAsync(id, options: options) is IUserMessage message) await message.PinAsync(options);
    });

    // ---- Answers ----

    private Task InBackground(Func<Task> work)
    {
        // Discord's library must not wait, or it loses the connection.
        _ = Task.Run(async () =>
        {
            try
            {
                await work();
            }
            catch (Exception e)
            {
                log.LogWarning("A Discord command could not be answered: {Kind}", e.GetType().Name);
            }
        });
        return Task.CompletedTask;
    }

    private async Task RunAsync(SocketSlashCommand command)
    {
        if (_handler is not { } handler) return;
        var options = command.Data.Options;
        var name = command.Data.Name;
        if (options.FirstOrDefault() is { Type: ApplicationCommandOptionType.SubCommand } sub) (name, options) = ($"{name} {sub.Name}", sub.Options);
        // Discord waits only three seconds for this first answer.
        await command.DeferAsync(ephemeral: handler.Commands.FirstOrDefault(info => info.Name == name)?.IsPrivate ?? true);
        var value = options.FirstOrDefault()?.Value;
        var reply = await handler.RunAsync(command.GuildId ?? 0, name,
            new BotRequest(Who(command.User), value as string, value is long number ? (int)Math.Clamp(number, int.MinValue, int.MaxValue) : 0, command.ChannelId ?? 0), _end.Token);
        await ShowAsync(command, reply);
    }

    private async Task PressAsync(SocketMessageComponent button)
    {
        if (_handler is not { } handler) return;
        // The button goes at once, as this may take a minute.
        await button.UpdateAsync(message =>
        {
            message.Embed = Embed(new ChatMessage("One moment…", null, ChatColor.Yellow));
            message.Components = new ComponentBuilder().Build();
        });
        await ShowAsync(button, await handler.PressAsync(button.GuildId ?? 0, button.Data.CustomId, new BotRequest(Who(button.User)), _end.Token));
    }

    private static Task ShowAsync(IDiscordInteraction interaction, ChatReply reply) => interaction.ModifyOriginalResponseAsync(message =>
    {
        message.Embed = Embed(reply.Message);
        message.AllowedMentions = AllowedMentions.None;
        message.Components = (reply.Button is { } id ? new ComponentBuilder().WithButton(reply.ButtonText, id, ButtonStyle.Danger) : new ComponentBuilder()).Build();
    });

    private static ChatUser Who(SocketUser user) => new(user.Id, user is SocketGuildUser { DisplayName: { } name } ? name : user.Username,
        user is SocketGuildUser member ? member.Roles.Select(role => role.Id).ToHashSet() : []);

    // ---- Translation ----

    internal static ApplicationCommandProperties[] Build(IReadOnlyList<CommandInfo> commands) => commands.GroupBy(info => info.Name.Split(' ')[0]).Select(group =>
    {
        var top = new SlashCommandBuilder().WithName(group.Key);
        foreach (var info in group)
        {
            var option = info.Option is not { } wanted ? null : new SlashCommandOptionBuilder().WithName(wanted.Name).WithDescription(wanted.Description).WithRequired(true)
                .WithType(wanted.Least is null ? ApplicationCommandOptionType.String : ApplicationCommandOptionType.Integer);
            if (info.Option is { Least: { } least, Most: { } most }) option!.WithMinValue(least).WithMaxValue(most);
            foreach (var choice in info.Option?.Choices ?? []) option!.AddChoice(choice.Text, choice.Value);
            if (info.Name.Split(' ') is [_, var verb])
            {
                top.WithDescription($"Controls the {(group.Key == "headless" ? "headless clients" : group.Key)}");
                var sub = new SlashCommandOptionBuilder().WithName(verb).WithDescription(info.Description).WithType(ApplicationCommandOptionType.SubCommand);
                top.AddOption(option is null ? sub : sub.AddOption(option));
            }
            else
            {
                top.WithDescription(info.Description);
                if (option is not null) top.AddOption(option);
            }
        }
        return (ApplicationCommandProperties)top.Build();
    }).ToArray();

    internal static Embed Embed(ChatMessage message)
    {
        var embed = new EmbedBuilder().WithTitle(message.Title).WithDescription(message.Text).WithColor(message.Color switch
        {
            ChatColor.Green => new Color(0x3BA55D),
            ChatColor.Yellow => new Color(0xF0B232),
            ChatColor.Red => new Color(0xDA373C),
            _ => new Color(0x5865F2),
        });
        foreach (var field in message.Fields) embed.AddField(field.Name, field.Text);
        return embed.Build();
    }

    private static ChatServer Read(SocketGuild guild) => new(guild.Id, guild.Name,
        guild.TextChannels.Where(channel => channel.ChannelType is ChannelType.Text or ChannelType.News).OrderBy(channel => channel.Position)
            .Select(channel => new ChatChannel(channel.Id, channel.Name, Lacks(guild, channel))).ToList(),
        // Not the role that everybody has, nor those of bots.
        guild.Roles.Where(role => !role.IsEveryone && !role.IsManaged).OrderByDescending(role => role.Position).Select(role => new ChatRole(role.Id, role.Name)).ToList());

    private static List<ChatRight> Lacks(SocketGuild guild, SocketTextChannel channel)
    {
        if (guild.CurrentUser is not { } self) return [];
        var may = self.GetPermissions(channel);
        return new (ChatRight Right, bool Has)[]
        {
            (ChatRight.View, may.ViewChannel), (ChatRight.Send, may.SendMessages), (ChatRight.Embed, may.EmbedLinks),
            (ChatRight.History, may.ReadMessageHistory), (ChatRight.Pin, may.PinMessages), (ChatRight.Manage, may.ManageChannel),
        }.Where(right => !right.Has).Select(right => right.Right).ToList();
    }

    // ---- Trouble ----

    private SocketTextChannel Channel(ulong id) => _client?.GetChannel(id) as SocketTextChannel ?? throw new ChatException(ChatTrouble.Gone, "The channel is gone.");

    private async Task AskAsync(CancellationToken ct, Func<RequestOptions, Task> ask)
    {
        try
        {
            await ask(new RequestOptions { CancelToken = ct, Timeout = 15_000 });
        }
        catch (RateLimitedException)
        {
            throw new ChatException(ChatTrouble.TooOften, "Discord allows this only now and then. It is tried again later.");
        }
        catch (HttpException e)
        {
            throw e.HttpCode switch
            {
                HttpStatusCode.NotFound => new ChatException(ChatTrouble.Gone, "Discord does not find the channel or message."),
                HttpStatusCode.Forbidden => new ChatException(ChatTrouble.NotAllowed, "The bot is not allowed to. Check its permissions in this channel."),
                HttpStatusCode.TooManyRequests => new ChatException(ChatTrouble.TooOften, "Discord allows this only now and then. It is tried again later."),
                _ => new ChatException(ChatTrouble.Other, $"Discord answered with error {(int)e.HttpCode}."),
            };
        }
        catch (Exception e) when (e is not (ChatException or OperationCanceledException) || e is OperationCanceledException && !ct.IsCancellationRequested)
        {
            log.LogWarning("Discord could not be reached: {Kind}", e.GetType().Name);
            throw new ChatException(ChatTrouble.Other, "Discord could not be reached.");
        }
    }

    private static bool IsRefusal(Exception? error) => error switch
    {
        null => false,
        HttpException { HttpCode: HttpStatusCode.Unauthorized } or WebSocketClosedException { CloseCode: WrongToken } => true,
        _ => IsRefusal(error.InnerException),
    };

    private async Task CloseAsync(DiscordSocketClient client)
    {
        try
        {
            await client.StopAsync();
            await client.DisposeAsync();
        }
        catch (Exception e)
        {
            log.LogWarning("The connection to Discord did not close properly: {Kind}", e.GetType().Name);
        }
    }
}
