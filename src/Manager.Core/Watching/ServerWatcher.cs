using Manager.Core.Mods;
using Manager.Core.Server;

namespace Manager.Core.Watching;

/// <summary>Finds out what has happened by comparing how things are with how they were. Not for several threads at once.</summary>
public sealed class ServerWatcher
{
    /// <summary>A stop that is part of a restart is followed by the start sooner than this.</summary>
    private static readonly TimeSpan RestartWithin = TimeSpan.FromSeconds(10);

    private readonly Dictionary<string, (GameRaid Raid, DateTimeOffset Since)> _raids = [];
    private IReadOnlyList<InstalledMod>? _mods;
    private ServerState? _state;
    private DateTimeOffset? _stoppedAt; // While it is not clear yet whether it is a restart.
    private bool _wentDown;
    private bool _knowsRaids;
    private string? _by;

    /// <summary>The raids that run, as far as is known, and since when.</summary>
    public IReadOnlyList<(GameRaid Raid, DateTimeOffset Since)> Raids => _raids.Values.ToList();

    public IReadOnlyList<ServerEvent> Observe(Snapshot now)
    {
        var events = new List<ServerEvent>();
        if (_state is { } before) ObserveServer(before, now, events);
        _state = now.State;
        ObserveRaids(now, events);
        ObserveMods(now, events);
        return events;
    }

    private void ObserveServer(ServerState before, Snapshot now, List<ServerEvent> events)
    {
        if (now.State != ServerState.Running) _by = now.By ?? _by; // Whoever did something before has nothing to do with it.
        if (now.State != before)
        {
            if (before == ServerState.Running) _wentDown = true;
            switch (now.State)
            {
                case ServerState.Running:
                    events.Add(new ServerUp());
                    (_wentDown, _stoppedAt, _by) = (false, null, null);
                    break;
                case ServerState.Starting when _wentDown:
                    events.Add(new ServerRestarting(_by));
                    (_wentDown, _stoppedAt, _by) = (false, null, null);
                    break;
                case ServerState.Stopped when _wentDown:
                    _stoppedAt = now.At;
                    break;
                case ServerState.Failed:
                    events.Add(new ServerCrashed());
                    (_wentDown, _stoppedAt, _by) = (false, null, null);
                    break;
            }
        }
        if (now.State != ServerState.Stopped || _stoppedAt is not { } since || now.At - since < RestartWithin) return;
        events.Add(new ServerStopped(_by));
        (_wentDown, _stoppedAt, _by) = (false, null, null);
    }

    private void ObserveRaids(Snapshot now, List<ServerEvent> events)
    {
        if (now.State != ServerState.Running)
        {
            _raids.Clear(); // They ended with the server.
            _knowsRaids = true;
            return;
        }
        if (now.Raids is not { } raids) return;
        foreach (var raid in raids)
            if (_raids.TryGetValue(raid.Id, out var known))
                // Players and the map are gone from it shortly before the raid is.
                _raids[raid.Id] = (raid with { Players = Math.Max(raid.Players, known.Raid.Players), Map = raid.Map ?? known.Raid.Map }, known.Since);
            else if (raid.Players > 0)
            {
                _raids[raid.Id] = (raid, now.At);
                if (_knowsRaids) events.Add(new RaidStarted(raid));
            }
        foreach (var (id, (raid, since)) in _raids.Where(known => raids.All(raid => raid.Id != known.Key)).ToList())
        {
            _raids.Remove(id);
            events.Add(new RaidEnded(raid, now.At - since));
        }
        _knowsRaids = true;
    }

    private void ObserveMods(Snapshot now, List<ServerEvent> events)
    {
        if (now.Mods is not { } mods) return;
        var before = _mods;
        _mods = mods;
        if (before is null) return;
        var old = before.ToDictionary(mod => mod.ModId);
        var news = mods.Where(mod => old.GetValueOrDefault(mod.ModId)?.Version != mod.Version)
            .Select(mod => new ModNews(mod.ModId, mod.Name, old.GetValueOrDefault(mod.ModId)?.Version, mod.Version, mod))
            .Concat(before.Where(mod => mods.All(other => other.ModId != mod.ModId)).Select(mod => new ModNews(mod.ModId, mod.Name, mod.Version, null, mod)))
            .OrderBy(mod => mod.Name, StringComparer.OrdinalIgnoreCase).ToList();
        if (news.Count > 0) events.Add(new ModsChanged(news));
    }
}
