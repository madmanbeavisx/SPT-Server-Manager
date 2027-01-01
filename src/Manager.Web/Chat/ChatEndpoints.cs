using System.Globalization;
using System.Text.Json;
using Manager.Core.Chat;

namespace Manager.Web.Chat;

/// <summary>The routes for the Discord bot. The token goes in, and never out.</summary>
internal static class ChatEndpoints
{
    private static readonly IReadOnlyDictionary<ChatRight, (string Name, long Bit)> Rights = new Dictionary<ChatRight, (string, long)>
    {
        [ChatRight.View] = ("View Channel", 1L << 10), [ChatRight.Send] = ("Send Messages", 1L << 11),
        [ChatRight.Embed] = ("Embed Links", 1L << 14), [ChatRight.History] = ("Read Message History", 1L << 16),
        [ChatRight.Pin] = ("Pin Messages", 1L << 51), [ChatRight.Manage] = ("Manage Channel", 1L << 4),
    };

    private static readonly ChatRight[] ForNews = [ChatRight.View, ChatRight.Send, ChatRight.Embed];

    private sealed record TokenRequest(string? Token);

    // IDs are texts, as they are too large for numbers in a browser.
    private sealed record SaveRequest(
        string? Server, string? StatusChannel, string? NewsChannel, string[]? PlayerRoles, string[]? ControlRoles, string[]? Muted, string? Address);

    public static void MapChat(this IEndpointRouteBuilder api)
    {
        var group = api.MapGroup("/discord");
        group.MapGet("", (BotStore store, IChatPlatform platform, BotService bot) => Page(store, platform, bot));
        group.MapPost("/token", async (TokenRequest request, BotStore store, IChatPlatform platform, BotService bot) =>
        {
            var token = request.Token?.Trim() ?? "";
            if (token.Length is < 50 or > 200 || token.Count(c => c == '.') != 2 || token.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not ('.' or '-' or '_')))
                throw new RefusedException(StatusCodes.Status400BadRequest, "This is not a bot token. Copy it from the Bot page of your application on Discord.");
            await bot.SetTokenAsync(token);
            return Page(store, platform, bot);
        });
        group.MapPost("/remove", async (BotStore store, IChatPlatform platform, BotService bot) =>
        {
            await bot.SetTokenAsync(null);
            return Page(store, platform, bot);
        });
        group.MapPost("/save", (SaveRequest request, BotStore store, IChatPlatform platform, BotService bot) =>
        {
            store.Save(Check(request, platform));
            bot.ForgetTroubles();
            return Page(store, platform, bot);
        });
    }

    private static BotSettings Check(SaveRequest request, IChatPlatform platform)
    {
        var server = platform.Servers.FirstOrDefault(server => server.Id == IdOf(request.Server))
            ?? throw new RefusedException(StatusCodes.Status400BadRequest, "Choose a Discord server that the bot is in.");
        var (players, control) = (Roles(request.PlayerRoles), Roles(request.ControlRoles));
        return new BotSettings(server.Id, Channel(request.StatusChannel), Channel(request.NewsChannel), players, control,
            (request.Muted ?? []).Select(kind => Enum.TryParse<NewsKind>(kind, true, out var known) && Enum.IsDefined(known) ? known : throw Wrong()).Distinct().ToList(),
            Address(request.Address));

        ulong? Channel(string? id) => string.IsNullOrEmpty(id) ? null
            : server.Channels.FirstOrDefault(channel => channel.Id == IdOf(id))?.Id ?? throw new RefusedException(StatusCodes.Status400BadRequest, "Choose channels of this Discord server.");

        List<ulong> Roles(string[]? ids) => (ids ?? []).Select(IdOf).Distinct()
            .Select(id => server.Roles.Any(role => role.Id == id) ? id!.Value : throw new RefusedException(StatusCodes.Status400BadRequest, "Choose roles of this Discord server.")).ToList();
    }

    private static string? Address(string? address)
    {
        address = address?.Trim().TrimEnd('/');
        if (string.IsNullOrEmpty(address)) return null;
        return Uri.TryCreate(address, UriKind.Absolute, out var uri) && uri.Scheme is "http" or "https" && uri is { PathAndQuery: "/", UserInfo: "", Fragment: "" } && address.Length <= 200
            ? uri.GetLeftPart(UriPartial.Authority)
            : throw new RefusedException(StatusCodes.Status400BadRequest, "Write the panel's address like http://203.0.113.5:8080.");
    }

    private static ulong? IdOf(string? text) => ulong.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out var id) ? id : null;
    private static RefusedException Wrong() => new(StatusCodes.Status400BadRequest, "The request could not be read.");

    private static object Page(BotStore store, IChatPlatform platform, BotService bot)
    {
        var settings = store.Settings;
        var servers = platform.Servers;
        return new
        {
            hasToken = store.Token is not null,
            state = JsonNamingPolicy.CamelCase.ConvertName(platform.State.ToString()),
            invite = platform.BotId is { } id
                ? $"https://discord.com/oauth2/authorize?client_id={id}&scope=bot+applications.commands&permissions={Rights.Values.Sum(right => right.Bit)}" : null,
            troubles = bot.Troubles.Concat(Missing(settings, servers)),
            servers = servers.Select(server => new
            {
                id = Text(server.Id),
                name = server.Name,
                channels = server.Channels.Select(channel => new { id = Text(channel.Id), name = channel.Name }),
                roles = server.Roles.Select(role => new { id = Text(role.Id), name = role.Name }),
            }),
            settings = new
            {
                server = Text(settings.Server),
                statusChannel = Text(settings.StatusChannel),
                newsChannel = Text(settings.NewsChannel),
                playerRoles = settings.PlayerRoles.Select(role => Text(role)),
                controlRoles = settings.ControlRoles.Select(role => Text(role)),
                muted = settings.Muted.Select(kind => JsonNamingPolicy.CamelCase.ConvertName(kind.ToString())),
                address = settings.Address,
            },
        };
    }

    private static IEnumerable<string> Missing(BotSettings settings, IReadOnlyList<ChatServer> servers)
    {
        var channels = servers.FirstOrDefault(server => server.Id == settings.Server)?.Channels ?? [];
        foreach (var (id, needs) in new[] { (settings.StatusChannel, Enum.GetValues<ChatRight>()), (settings.NewsChannel, ForNews) })
            if (channels.FirstOrDefault(channel => channel.Id == id) is { } channel && channel.Lacks.Intersect(needs).ToList() is { Count: > 0 } lacks)
                yield return $"In #{channel.Name} the bot lacks: {string.Join(", ", lacks.Select(right => Rights[right].Name))}.";
    }

    private static string? Text(ulong? id) => id?.ToString(CultureInfo.InvariantCulture);
}
