using Manager.Core.Mods;
using Manager.Core.Server;
using Manager.Core.Watching;

namespace Manager.Tests;

public sealed class ServerWatcherTests
{
    private static readonly GameRaid Customs = new("r1", "Headless 1", "h1", "Customs", 2);

    private readonly ServerWatcher _watcher = new();
    private DateTimeOffset _now = new(2027, 1, 1, 12, 0, 0, TimeSpan.Zero);
    private ServerState _state = ServerState.Running;
    private IReadOnlyList<GameRaid>? _raids = [];
    private IReadOnlyList<InstalledMod>? _mods = [];
    private string? _reason;

    private IReadOnlyList<ServerEvent> Look(double seconds = 10)
    {
        _now += TimeSpan.FromSeconds(seconds);
        return _watcher.Observe(new Snapshot(_now, _state, _raids, _mods, _reason));
    }

    private IReadOnlyList<ServerEvent> Look(ServerState state, double seconds = 1)
    {
        _state = state;
        return Look(seconds);
    }

    private static InstalledMod Mod(int id, string version, string name = "A mod") => new(id, "g", name, version, 1, false, [], [], []);

    [Fact]
    public void The_first_look_tells_nothing()
    {
        (_raids, _mods) = ([Customs], [Mod(1, "1.0")]);
        Assert.Empty(Look());
        Assert.Empty(Look());
    }

    [Fact]
    public void A_start_is_told_once()
    {
        _state = ServerState.Stopped;
        Look();
        Assert.Empty(Look(ServerState.Starting));
        Assert.Equal([new ServerUp()], Look(ServerState.Running));
        Assert.Empty(Look());
    }

    [Fact]
    public void A_stop_is_told_when_it_stays_stopped()
    {
        Look();
        _reason = "Alex";
        Assert.Empty(Look(ServerState.Stopping));
        _reason = null;
        Assert.Empty(Look(ServerState.Stopped));
        Assert.Equal([new ServerStopped("Alex")], Look(11));
        Assert.Empty(Look(100));
    }

    [Fact]
    public void A_restart_is_one_message_and_then_the_server_is_up()
    {
        Look();
        Look(ServerState.Stopping);
        Look(ServerState.Stopped);
        Assert.Equal([new ServerRestarting(null)], Look(ServerState.Starting));
        Assert.Equal([new ServerUp()], Look(ServerState.Running));
    }

    [Fact]
    public void A_restart_that_was_too_quick_to_see_the_stop_is_told_too()
    {
        Look();
        Assert.Equal([new ServerRestarting(null)], Look(ServerState.Starting));
    }

    [Fact]
    public void A_crash_is_not_a_stop()
    {
        Look();
        Assert.Equal([new ServerCrashed()], Look(ServerState.Failed));
        Assert.Empty(Look());
        Assert.Empty(Look(ServerState.Starting));
        Assert.Equal([new ServerUp()], Look(ServerState.Running));
    }

    [Fact]
    public void A_start_that_fails_is_a_crash()
    {
        _state = ServerState.Stopped;
        Look();
        Look(ServerState.Starting);
        Assert.Equal([new ServerCrashed()], Look(ServerState.Failed));
    }

    [Fact]
    public void A_raid_is_told_at_its_start_and_its_end()
    {
        Look();
        _raids = [Customs with { Players = 0, Map = null }];
        Assert.Empty(Look()); // Nobody is in it yet.
        _raids = [Customs];
        Assert.Equal([new RaidStarted(Customs)], Look());
        _raids = [Customs with { Players = 3 }];
        Assert.Empty(Look(1190));
        _raids = [Customs with { Players = 0, Map = null }]; // The players leave before the raid is gone.
        Assert.Empty(Look());
        _raids = [];
        Assert.Equal([new RaidEnded(Customs with { Players = 3 }, TimeSpan.FromSeconds(1210))], Look());
    }

    [Fact]
    public void A_raid_goes_on_while_Fika_does_not_answer()
    {
        Look();
        _raids = [Customs];
        Look();
        _raids = null;
        Assert.Empty(Look(60));
        _raids = [Customs];
        Assert.Empty(Look());
    }

    [Fact]
    public void Raids_that_end_with_the_server_are_not_told_one_by_one()
    {
        Look();
        _raids = [Customs];
        Look();
        _raids = null;
        Assert.Equal([new ServerCrashed()], Look(ServerState.Failed));
        Look(ServerState.Starting);
        _raids = [];
        Assert.Equal([new ServerUp()], Look(ServerState.Running));
    }

    [Fact]
    public void Changed_mods_are_told_together()
    {
        _mods = [Mod(1, "1.0", "Stays"), Mod(2, "1.0", "Newer"), Mod(3, "1.0", "Gone")];
        Look();
        _mods = null; // While a change works on them.
        Assert.Empty(Look());
        _mods = [Mod(1, "1.0", "Stays"), Mod(2, "1.1", "Newer"), Mod(4, "2.0", "Added")];
        var news = Assert.IsType<ModsChanged>(Assert.Single(Look())).Mods;
        Assert.Equal([("Added", null, "2.0"), ("Gone", "1.0", null), ("Newer", "1.0", "1.1")], news.Select(mod => (mod.Name, mod.From, mod.To)));
        Assert.Empty(Look());
    }
}
