using System.Collections.Concurrent;
using Manager.Core.Chat;
using Manager.Core.Watching;
using Manager.Web.News;

namespace Manager.Web.Chat;

/// <summary>
/// Keeps the bot connected, its commands known to Discord, the status channel current, and sends the news. Nothing
/// else in the manager waits for it.
/// </summary>
internal sealed class BotService : IDisposable
{
    private const int MostNews = 100;
    private static readonly TimeSpan TooOld = TimeSpan.FromMinutes(10);
    private static readonly TimeSpan TryAgain = TimeSpan.FromMinutes(1);
    private static readonly TimeSpan Goodbye = TimeSpan.FromSeconds(5);

    private readonly IChatPlatform _platform;
    private readonly IChatHandler _handler;
    private readonly BotStore _store;
    private readonly StatusChannel _status;
    private readonly FactReader _facts;
    private readonly EventTexts _texts;
    private readonly NewsHub _hub;
    private readonly TimeProvider _time;
    private readonly ILogger<BotService> _log;

    private readonly SemaphoreSlim _busy = new(1, 1);
    private readonly ConcurrentQueue<(ServerEvent News, DateTimeOffset At)> _news = new();
    private readonly ConcurrentDictionary<string, string> _troubles = new();
    private (int Session, ulong Server)? _registered;
    private DateTimeOffset _nextTry;
    private volatile bool _closed;

    public BotService(
        IChatPlatform platform, IChatHandler handler, BotStore store, StatusChannel status, FactReader facts, EventTexts texts,
        NewsHub hub, TimeProvider time, ILogger<BotService> log)
    {
        (_platform, _handler, _store, _status, _facts, _texts, _hub, _time, _log) = (platform, handler, store, status, facts, texts, hub, time, log);
        hub.Heard += Hear;
    }

    /// <summary>What does not work just now, for the user.</summary>
    public IReadOnlyList<string> Troubles => _troubles.Values.Order().ToList();

    /// <summary>Forgets what did not work, as other channels may be chosen now. What still does not work shows again.</summary>
    public void ForgetTroubles() => _troubles.Clear();

    public void Dispose() => _hub.Heard -= Hear;

    /// <summary>Connects with a new token, or disconnects for good if it is null.</summary>
    public async Task SetTokenAsync(string? token)
    {
        await _busy.WaitAsync();
        try
        {
            await _platform.DisconnectAsync();
            _store.SaveToken(token);
            _troubles.Clear();
            _nextTry = default;
        }
        finally
        {
            _busy.Release();
        }
    }

    /// <summary>Brings everything but the news up to date. Call it every few seconds.</summary>
    public async Task UpdateAsync(CancellationToken ct)
    {
        await _busy.WaitAsync(ct);
        try
        {
            if (_closed) return;
            if (_platform.State == ChatState.Off && _time.GetUtcNow() >= _nextTry && _store.Token is { } token)
            {
                _nextTry = _time.GetUtcNow() + TryAgain;
                await _platform.ConnectAsync(token, _handler, ct);
            }
            if (Server() is not { } server) return;
            if (_registered != (_platform.Session, server.Id))
                await TryAsync("commands", "The commands could not be set up", async () =>
                {
                    await _platform.RegisterAsync(server.Id, _handler.Commands, ct);
                    _registered = (_platform.Session, server.Id);
                });
            await UpdateStatusAsync(server, false, ct);
        }
        finally
        {
            _busy.Release();
        }
    }

    /// <summary>Sends the waiting news. Changelogs may take a while, so nothing else waits for this.</summary>
    public async Task SendNewsAsync(CancellationToken ct)
    {
        while (_news.TryPeek(out var next))
        {
            var wanted = _store.Settings is { NewsChannel: not null } settings && _store.Token is not null && !settings.Muted.Contains(EventTexts.KindOf(next.News));
            if (wanted && _time.GetUtcNow() - next.At < TooOld)
            {
                if (Server() is not { } server) return; // It waits for the connection.
                var id = _store.Settings.NewsChannel!.Value;
                await TryAsync("news", "News could not be sent", async () =>
                {
                    if (server.Channels.All(channel => channel.Id != id)) throw new ChatException(ChatTrouble.Gone, "The channel for news is gone.");
                    await _platform.PostAsync(id, await _texts.WriteAsync(next.News, ct), ct);
                });
            }
            _news.TryDequeue(out _);
        }
    }

    /// <summary>Shows in Discord that the server goes down with the manager, if that works quickly, and disconnects.</summary>
    public async Task CloseAsync()
    {
        using var limit = new CancellationTokenSource(Goodbye);
        var mine = false;
        _closed = true;
        try
        {
            await _busy.WaitAsync(limit.Token);
            mine = true;
            if (Server() is { } server) await UpdateStatusAsync(server, true, limit.Token);
            await _platform.DisconnectAsync().WaitAsync(limit.Token);
        }
        catch (Exception e)
        {
            _log.LogWarning("The Discord bot could not say goodbye: {Reason}", e.GetType().Name);
        }
        finally
        {
            if (mine) _busy.Release();
        }
    }

    private void Hear(ServerEvent news)
    {
        _news.Enqueue((news, _time.GetUtcNow()));
        while (_news.Count > MostNews) _news.TryDequeue(out _);
    }

    private ChatServer? Server() => _platform.State != ChatState.Connected ? null : _platform.Servers.FirstOrDefault(server => server.Id == _store.Settings.Server);

    private async Task UpdateStatusAsync(ChatServer server, bool closing, CancellationToken ct)
    {
        if (_store.Settings.StatusChannel is not { } id)
        {
            _troubles.TryRemove("status", out _);
            return;
        }
        await TryAsync("status", "The status channel could not be updated", async () => await _status.UpdateAsync(
            server.Channels.FirstOrDefault(channel => channel.Id == id) ?? throw new ChatException(ChatTrouble.Gone, "The status channel is gone."),
            _facts.Read(), closing, ct));
    }

    private async Task TryAsync(string what, string trouble, Func<Task> work)
    {
        try
        {
            await work();
            _troubles.TryRemove(what, out _);
        }
        catch (ChatException e)
        {
            var text = $"{trouble}. {e.Message}";
            if (_troubles.GetValueOrDefault(what) != text) _log.LogWarning("Discord: {Trouble}", text);
            _troubles[what] = text;
        }
    }
}
