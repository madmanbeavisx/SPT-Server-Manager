using System.Diagnostics;
using Manager.Core;
using Manager.Core.Headless;
using Manager.Core.Server;

namespace Manager.Tests;

/// <summary>Fika's side in memory.</summary>
internal sealed class FakeFikaHeadless : IFikaHeadless
{
    private int _next;

    public volatile IReadOnlyDictionary<string, int>? Connected;
    public Dictionary<string, string> Names { get; } = [];
    public FikaWide? Wide { get; set; } = new(1, true);
    public string? Trouble { get; set; }

    public Task<IReadOnlyDictionary<string, int>?> ConnectedAsync(CancellationToken ct) => Task.FromResult(Connected);

    public Task<string> ProfileAsync(IReadOnlySet<string> used, CancellationToken ct) =>
        Trouble is null ? Task.FromResult("profile-" + ++_next) : throw new HeadlessRefusedException(Trouble);

    public void Name(string profileId, string? name)
    {
        if (name is null) Names.Remove(profileId);
        else Names[profileId] = name;
    }

    public FikaWide? ReadWide() => Wide;
    public void WriteWide(FikaWide value) => Wide = value;
}

public sealed class HeadlessWithSptTests : IAsyncDisposable
{
    private readonly string _temp = Directory.CreateTempSubdirectory("headless-spt-").FullName;
    private readonly FakeTime _time = new();
    private readonly FakePlace _place = new();
    private readonly FakeSpt _spt = new();
    private readonly FakeFikaHeadless _fika = new();
    private readonly HeadlessStore _store;
    private readonly HeadlessFleet _fleet;
    private readonly ServerWithHeadless _server;

    public HeadlessWithSptTests()
    {
        var paths = new ManagerPaths(Path.Combine(_temp, "spt"), Path.Combine(_temp, "data"));
        _store = new HeadlessStore(paths);
        var supervisor = new HeadlessSupervisor([_place], (id, _) => Task.FromResult(_store.Load().Clients.Single(c => c.Id == id)), new Uri("https://127.0.0.1:6969"), _time);
        _fleet = new HeadlessFleet(_store, supervisor, _fika, _time, _ => { });
        _server = new ServerWithHeadless(_spt, _fleet);
    }

    public async ValueTask DisposeAsync()
    {
        await _server.StopAsync(default);
        _fleet.Dispose();
        Directory.Delete(_temp, true);
    }

    private HeadlessClient Add(string name, bool withSpt = true)
    {
        var client = new HeadlessClient(Guid.NewGuid(), "profile-" + name, new HeadlessSettings(name, HeadlessPlaceKind.Windows, 25566 + _store.Load().Clients.Count, "10.0.0.5", withSpt));
        var list = _store.Load();
        _store.Save(list with { Clients = [.. list.Clients, client] });
        return client;
    }

    private static async Task Until(Func<bool> condition)
    {
        for (var watch = Stopwatch.StartNew(); !condition(); await Task.Delay(5))
            Assert.True(watch.Elapsed < TimeSpan.FromSeconds(10), "It did not happen.");
    }

    private Task RunsAsync(HeadlessClient client) => Until(() => _fleet.IsRunning(client.Id));

    /// <summary>Lets time pass until something is so.</summary>
    private async Task PassUntil(Func<bool> condition) => await Until(() =>
    {
        _time.Advance(TimeSpan.FromSeconds(1));
        return condition();
    });

    [Fact]
    public async Task Clients_start_after_SPT_is_healthy_and_stop_before_it()
    {
        var one = Add("one");
        _spt.OnStart = _ => Assert.False(_place.IsRunning(one.Id));
        await _server.StartAsync(default);
        await RunsAsync(one);

        var held = _spt.HoldStop();
        var stop = _server.StopAsync(default);
        await Until(() => _spt.State == ServerState.Stopping);
        Assert.False(_place.IsRunning(one.Id)); // Gone before SPT was even asked.
        held.SetResult();
        await stop;
    }

    [Fact]
    public async Task Clients_start_one_after_another()
    {
        var (one, two) = (Add("one"), Add("two"));
        await _server.StartAsync(default);
        await RunsAsync(one);
        await Task.Delay(50);
        Assert.Empty(_place.StartedOf(two.Id));
        _fika.Connected = new Dictionary<string, int> { ["profile-one"] = 0 };
        await PassUntil(() => _fleet.IsRunning(two.Id));
    }

    [Fact]
    public async Task One_that_waits_for_its_turn_says_so_and_can_be_stopped()
    {
        var (one, two) = (Add("one"), Add("two"));
        Assert.Equal(HeadlessState.Stopped, _fleet.View(two.Id).State);
        await _server.StartAsync(default);
        await RunsAsync(one);
        Assert.Equal(HeadlessState.Queued, _fleet.View(two.Id).State);

        await _fleet.StopAsync(two.Id, default);
        Assert.Equal(HeadlessState.Stopped, _fleet.View(two.Id).State);
    }

    [Fact]
    public async Task Nobody_waits_for_a_turn_while_SPT_is_off()
    {
        var (one, two) = (Add("one"), Add("two"));
        await _server.StartAsync(default);
        await RunsAsync(one);
        await _server.StopAsync(default);
        Assert.Equal(HeadlessState.Stopped, _fleet.View(two.Id).State);
    }

    [Fact]
    public async Task One_that_does_not_connect_does_not_hold_up_the_next()
    {
        var two = (Add("one"), Add("two")).Item2;
        await _server.StartAsync(default);
        await PassUntil(() => _fleet.IsRunning(two.Id));
    }

    [Fact]
    public async Task Not_when_mods_were_rejected()
    {
        var one = Add("one");
        _spt.ModsRejected = true;
        await _server.StartAsync(default);
        await Task.Delay(100);
        Assert.Empty(_place.StartedOf(one.Id));

        await _server.StopAsync(default);
        _spt.ModsRejected = false; // The mod was taken out.
        await _server.StartAsync(default);
        await RunsAsync(one);
    }

    [Fact]
    public async Task The_ones_that_ran_come_back_and_a_stopped_one_does_not()
    {
        var (ran, stopped) = (Add("ran", withSpt: false), Add("stopped", withSpt: false));
        await _server.StartAsync(default);
        await _fleet.StartAsync(ran, default);
        await _fleet.StartAsync(stopped, default);
        await RunsAsync(ran);
        await RunsAsync(stopped);
        await _fleet.StopAsync(stopped.Id, default);

        await _server.StopAsync(default);
        await _server.StartAsync(default);
        await Until(() => _place.StartedOf(ran.Id).Count == 2);
        await PassUntil(() => _fleet.View(ran.Id).State == HeadlessState.Starting);
        Assert.Single(_place.StartedOf(stopped.Id));
    }

    [Fact]
    public async Task A_stop_right_after_the_start_loses_nobody()
    {
        var (one, two) = (Add("one", withSpt: false), Add("two", withSpt: false));
        await _server.StartAsync(default);
        await _fleet.StartAsync(one, default);
        await _fleet.StartAsync(two, default);
        await RunsAsync(one);
        await RunsAsync(two);
        await _server.StopAsync(default);
        await _server.StartAsync(default); // Only the first one is started, the other still waits.
        await Until(() => _place.StartedOf(one.Id).Count + _place.StartedOf(two.Id).Count == 3);
        await _server.StopAsync(default);
        await _server.StartAsync(default);
        await PassUntil(() => _fleet.IsRunning(one.Id) && _fleet.IsRunning(two.Id));
    }

    [Fact]
    public async Task The_warning_names_the_raid()
    {
        var one = Add("Raid host 1");
        await _server.StartAsync(default);
        await RunsAsync(one);
        Assert.Null(_fleet.RaidWarning());
        _fika.Connected = new Dictionary<string, int> { ["profile-Raid host 1"] = 4 };
        await PassUntil(() => _fleet.RaidWarning() is not null);
        Assert.Equal("A raid with 3 players is running on Raid host 1. It ends.", _fleet.RaidWarning());
    }

    [Fact]
    public async Task Leftover_clients_are_followed_if_SPT_is_there_too_and_end_with_it()
    {
        var one = Add("one");
        _place.Leftovers[one.Id] = new FakePlace.Program();
        _spt.Leftover = true;
        Assert.True(_server.TakeOverLeftover());
        await RunsAsync(one);
        await _server.StopAsync(default);
        Assert.False(_place.IsRunning(one.Id));
    }

    [Fact]
    public async Task Leftover_clients_without_SPT_are_ended_before_it_starts()
    {
        var one = Add("one", withSpt: false);
        var leftover = _place.Leftovers[one.Id] = new FakePlace.Program();
        Assert.False(_server.TakeOverLeftover());
        _spt.OnStart = _ => Assert.True(leftover.Exited.IsCompleted);
        await _server.StartAsync(default);
        await Until(() => _place.StartedOf(one.Id).Count == 1); // It ran, so it comes back.
    }

    [Fact]
    public async Task A_broken_list_does_not_keep_SPT_from_running()
    {
        Add("one");
        File.WriteAllText(Path.Combine(_temp, "data", "headless.json"), "{");
        Assert.False(_server.TakeOverLeftover());
        await _server.StartAsync(default);
        Assert.Equal(ServerState.Running, _server.State);
        await _server.StopAsync(default);
        Assert.Equal(ServerState.Stopped, _server.State);
    }
}
