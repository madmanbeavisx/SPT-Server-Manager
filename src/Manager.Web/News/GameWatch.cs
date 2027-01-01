using Manager.Core.Mods;
using Manager.Core.Server;
using Manager.Core.Watching;

namespace Manager.Web.News;

/// <summary>Looks at SPT, the game and the mods again and again, and tells what has changed.</summary>
internal sealed class GameWatch(
    IServerProcess spt, IFikaGame fika, IModStore mods, OperationGate gate, NewsHub news, TimeProvider time)
{
    /// <summary>The game and the mods are looked at less often than SPT.</summary>
    private static readonly TimeSpan Every = TimeSpan.FromSeconds(10);

    private readonly ServerWatcher _watcher = new();
    private DateTimeOffset _next;
    private volatile GameView? _game;
    private volatile IReadOnlyList<(GameRaid Raid, DateTimeOffset Since)> _raids = [];

    /// <summary>Who plays, as of the last look. Null if it is not known.</summary>
    public GameView? Game => _game;

    public IReadOnlyList<(GameRaid Raid, DateTimeOffset Since)> Raids => _raids;

    /// <summary>Only one at a time.</summary>
    public async Task LookAsync(CancellationToken ct)
    {
        var now = time.GetUtcNow();
        IReadOnlyList<InstalledMod>? installed = null;
        GameView? fresh = null;
        if (now >= _next)
        {
            _next = now + Every;
            fresh = _game = spt.State == ServerState.Running ? await fika.ReadAsync(ct) : null;
            installed = Installed();
        }
        var events = _watcher.Observe(new Snapshot(time.GetUtcNow(), spt.State, fresh?.Raids, installed, gate.By));
        _raids = _watcher.Raids;
        foreach (var happened in events) news.Publish(happened);
    }

    // Not while a change works on the list, which would be told in pieces.
    private IReadOnlyList<InstalledMod>? Installed()
    {
        if (gate.Current is { IsChange: true }) return null;
        try
        {
            var installed = mods.Load();
            return gate.Current is { IsChange: true } ? null : installed;
        }
        catch (InvalidDataException)
        {
            return null; // The page tells that.
        }
    }
}
