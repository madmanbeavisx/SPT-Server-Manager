using System.Diagnostics;
using Manager.Core.Headless;
using Manager.Core.Server;

namespace Manager.Tests;

/// <summary>A place without real programs.</summary>
internal sealed class FakePlace : IHeadlessPlace
{
    private readonly Lock _lock = new();
    private readonly List<(Guid Id, Program Program)> _started = [];

    public HeadlessPlaceKind Kind => HeadlessPlaceKind.Windows;
    public string? WhyNot { get; set; }
    public Dictionary<Guid, Program> Leftovers { get; } = [];

    /// <summary>The names of the clients, each time one is started.</summary>
    public IReadOnlyList<string> Names { get; private set; } = [];

    public IReadOnlyList<Program> StartedOf(Guid id)
    {
        lock (_lock) return _started.Where(start => start.Id == id).Select(start => start.Program).ToList();
    }

    public bool IsRunning(Guid id) => StartedOf(id).LastOrDefault() is { } last ? !last.Exited.IsCompleted : Leftovers.GetValueOrDefault(id) is { Exited.IsCompleted: false };

    public ILaunchedProcess Start(HeadlessClient client, Uri spt)
    {
        lock (_lock)
        {
            var program = new Program();
            _started.Add((client.Id, program));
            Names = [.. Names, client.Settings.Name];
            return program;
        }
    }

    public ILaunchedProcess? FindLeftover(HeadlessClient client) => Leftovers.GetValueOrDefault(client.Id);

    public Task EndAsync(HeadlessClient client, CancellationToken ct)
    {
        foreach (var program in StartedOf(client.Id)) program.Kill();
        if (Leftovers.TryGetValue(client.Id, out var leftover)) leftover.Kill();
        return Task.CompletedTask;
    }

    public IReadOnlyList<string> Log(HeadlessClient client) => ["one", "the last line"];

    internal sealed class Program : ILaunchedProcess
    {
        private readonly TaskCompletionSource<int> _exited = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public int Id => 1;
        public Task<int> Exited => _exited.Task;
        public void Kill() => _exited.TrySetResult(1);
        public Task ReadOutputAsync(Action<string> line) => Task.CompletedTask;
    }
}

public sealed class HeadlessSupervisorTests : IAsyncDisposable
{
    private static readonly Uri Spt = new("https://127.0.0.1:6969");
    private static readonly TimeSpan Restart = TimeSpan.FromSeconds(3);

    private readonly FakeTime _time = new();
    private readonly FakePlace _place = new();
    private readonly List<HeadlessClient> _clients = [Client("one"), Client("two")];
    private readonly HeadlessSupervisor _supervisor;
    private Exception? _trouble;

    public HeadlessSupervisorTests() => _supervisor = new HeadlessSupervisor([_place], (id, _) =>
        _trouble is null ? Task.FromResult(_clients.Single(c => c.Id == id)) : Task.FromException<HeadlessClient>(_trouble), Spt, _time);

    public async ValueTask DisposeAsync()
    {
        foreach (var client in _clients) await _supervisor.StopAsync(client.Id, default);
    }

    private static HeadlessClient Client(string name) => new(Guid.NewGuid(), "profile-" + name,
        new HeadlessSettings(name, HeadlessPlaceKind.Windows, 25566, "10.0.0.5", true));

    private HeadlessClient One => _clients[0];
    private HeadlessClient Two => _clients[1];
    private HeadlessState State(HeadlessClient client) => _supervisor.View(client.Id).State;

    private static async Task Until(Func<bool> condition)
    {
        for (var watch = Stopwatch.StartNew(); !condition(); await Task.Delay(5))
            Assert.True(watch.Elapsed < TimeSpan.FromSeconds(10), "It did not happen.");
    }

    private async Task<FakePlace.Program> StartedAsync(HeadlessClient client, int times = 1)
    {
        await Until(() => _place.StartedOf(client.Id).Count == times && _supervisor.IsRunning(client.Id));
        return _place.StartedOf(client.Id)[^1];
    }

    private async Task<FakePlace.Program> StartAsync(HeadlessClient client)
    {
        await _supervisor.StartAsync(client, default);
        return await StartedAsync(client);
    }

    private void Report(params (HeadlessClient Client, int Players)[] connected) =>
        _supervisor.Report(connected.ToDictionary(c => c.Client.ProfileId!, c => c.Players));

    private async Task<FakePlace.Program> EndAndRestartAsync(HeadlessClient client, TimeSpan after)
    {
        var times = _place.StartedOf(client.Id).Count;
        _time.Advance(after);
        _place.StartedOf(client.Id)[^1].Kill();
        await _time.TimerStarted(Restart);
        Assert.Equal(times, _place.StartedOf(client.Id).Count);
        _time.Advance(Restart);
        return await StartedAsync(client, times + 1);
    }

    private async Task ConnectAsync(HeadlessClient client)
    {
        _time.Advance(TimeSpan.FromSeconds(45));
        Report((client, 0));
        await Until(() => State(client) == HeadlessState.Ready);
    }

    [Fact]
    public async Task Follows_what_Fika_says()
    {
        Assert.Equal(HeadlessState.Stopped, State(One));
        await StartAsync(One);
        Assert.Equal(HeadlessState.Starting, State(One));
        await ConnectAsync(One);
        Report((One, 3));
        Assert.Equal((HeadlessState.InRaid, 2), (State(One), _supervisor.View(One.Id).Players)); // The host counts too.
        Report((One, 0));
        Assert.Equal((HeadlessState.Ready, 0), (State(One), _supervisor.View(One.Id).Players));
    }

    [Fact]
    public async Task Starts_again_after_a_raid_with_the_settings_of_now()
    {
        await StartAsync(One);
        _clients[0] = One with { Settings = One.Settings with { Name = "renamed" } };
        await EndAndRestartAsync(One, TimeSpan.FromMinutes(10));
        Assert.Equal(["one", "renamed"], _place.Names);
    }

    [Fact]
    public async Task Gives_up_after_five_quick_ends()
    {
        await StartAsync(One);
        for (var i = 0; i < 4; i++) await EndAndRestartAsync(One, TimeSpan.FromSeconds(50));
        _place.StartedOf(One.Id)[^1].Kill();
        await Until(() => State(One) == HeadlessState.GivenUp);
        _time.Advance(TimeSpan.FromMinutes(5));
        Assert.Equal(5, _place.StartedOf(One.Id).Count);
        Assert.Contains("the last line", _supervisor.View(One.Id).Reason);

        await _supervisor.StartAsync(One, default); // The user can try again.
        await StartedAsync(One, 6);
    }

    [Fact]
    public async Task A_long_run_resets_the_count()
    {
        await StartAsync(One);
        for (var i = 0; i < 4; i++) await EndAndRestartAsync(One, TimeSpan.FromSeconds(5));
        await EndAndRestartAsync(One, TimeSpan.FromMinutes(2));
        for (var i = 0; i < 4; i++) await EndAndRestartAsync(One, TimeSpan.FromSeconds(5));
    }

    [Fact]
    public async Task Is_stuck_after_five_minutes_and_restarted_once()
    {
        await StartAsync(One);
        _time.Advance(TimeSpan.FromMinutes(4.9));
        Report();
        Assert.True(_place.IsRunning(One.Id));
        _time.Advance(TimeSpan.FromMinutes(0.2));
        Report();
        await _time.TimerStarted(Restart);
        _time.Advance(Restart);
        await StartedAsync(One, 2);

        _time.Advance(TimeSpan.FromMinutes(5.1));
        Report();
        await Until(() => State(One) == HeadlessState.Stuck);
        Assert.False(_place.IsRunning(One.Id));
        Assert.NotNull(_supervisor.View(One.Id).Reason);
        _time.Advance(TimeSpan.FromMinutes(5));
        Assert.Equal(2, _place.StartedOf(One.Id).Count);
    }

    [Fact]
    public async Task Without_an_answer_from_Fika_nothing_is_stuck()
    {
        await StartAsync(One);
        _time.Advance(TimeSpan.FromHours(1)); // No report at all.
        Assert.Equal(HeadlessState.Starting, State(One));
        Assert.True(_place.IsRunning(One.Id));
    }

    [Fact]
    public async Task A_client_in_a_raid_is_never_restarted()
    {
        await StartAsync(One);
        await ConnectAsync(One);
        Report((One, 2));
        for (var i = 0; i < 10; i++)
        {
            _time.Advance(TimeSpan.FromMinutes(1));
            Report();
        }
        Assert.Equal(HeadlessState.InRaid, State(One));
        Assert.Single(_place.StartedOf(One.Id));
        Assert.True(_place.IsRunning(One.Id));
    }

    [Fact]
    public async Task A_late_answer_about_the_run_before_does_not_count()
    {
        await StartAsync(One);
        await ConnectAsync(One);
        Report((One, 2));
        await EndAndRestartAsync(One, TimeSpan.FromMinutes(10));
        Report((One, 2));
        Assert.Equal(HeadlessState.Starting, State(One));
    }

    [Fact]
    public async Task A_client_that_lost_Fika_has_five_minutes_again()
    {
        await StartAsync(One);
        await ConnectAsync(One);
        _time.Advance(TimeSpan.FromHours(1));
        Report();
        Assert.Equal(HeadlessState.Starting, State(One));
        Assert.True(_place.IsRunning(One.Id));
        Report((One, 0));
        Assert.Equal(HeadlessState.Ready, State(One));
    }

    [Fact]
    public async Task Waiting_for_players_is_not_stuck()
    {
        await StartAsync(One);
        await ConnectAsync(One);
        for (var i = 0; i < 60; i++)
        {
            _time.Advance(TimeSpan.FromMinutes(1));
            Report((One, 0));
        }
        Assert.Equal(HeadlessState.Ready, State(One));
        Assert.Single(_place.StartedOf(One.Id));
    }

    [Fact]
    public async Task Gets_new_mods_as_soon_as_no_raid_is_running()
    {
        await StartAsync(One);
        await ConnectAsync(One);
        Report((One, 2));
        _supervisor.Renew();
        Report((One, 2));
        Assert.True(_place.IsRunning(One.Id));
        Report((One, 0));
        await _time.TimerStarted(Restart);
        _time.Advance(Restart);
        await StartedAsync(One, 2);

        await ConnectAsync(One); // Only once.
        Report((One, 0));
        Assert.Equal(HeadlessState.Ready, State(One));
        Assert.Equal(2, _place.StartedOf(One.Id).Count);
    }

    [Fact]
    public async Task Stop_ends_the_loop()
    {
        await StartAsync(One);
        await _supervisor.StopAsync(One.Id, default);
        Assert.Equal(HeadlessState.Stopped, State(One));
        Assert.False(_place.IsRunning(One.Id));
        _time.Advance(TimeSpan.FromMinutes(1));
        Assert.Single(_place.StartedOf(One.Id));
        await _supervisor.StopAsync(One.Id, default); // Nothing to do.
        await _supervisor.StartAsync(One, default);
        await StartedAsync(One, 2);
    }

    [Fact]
    public async Task Starting_twice_is_one_start()
    {
        await StartAsync(One);
        await _supervisor.StartAsync(One, default);
        Assert.Single(_place.StartedOf(One.Id));
    }

    [Fact]
    public async Task Two_clients_do_not_affect_each_other()
    {
        await StartAsync(One);
        await StartAsync(Two);
        await ConnectAsync(Two);
        for (var i = 0; i < 2; i++) await EndAndRestartAsync(One, TimeSpan.FromSeconds(5));
        await _supervisor.StopAsync(One.Id, default);
        Assert.Equal((HeadlessState.Stopped, HeadlessState.Ready), (State(One), State(Two)));
        Assert.Single(_place.StartedOf(Two.Id));
    }

    [Fact]
    public async Task A_leftover_is_taken_over_and_not_started_twice()
    {
        Assert.False(_supervisor.TakeOver(One));
        var leftover = _place.Leftovers[One.Id] = new FakePlace.Program();
        Assert.True(_supervisor.TakeOver(One));
        await _supervisor.StartAsync(One, default);
        Assert.Empty(_place.StartedOf(One.Id));
        await Until(() => _supervisor.IsRunning(One.Id)); // It is followed in the background.
        Report((One, 2)); // It may be in a raid since long ago.
        await Until(() => State(One) == HeadlessState.InRaid);

        _place.Leftovers.Clear();
        _time.Advance(TimeSpan.FromMinutes(10));
        leftover.Kill();
        await _time.TimerStarted(Restart);
        _time.Advance(Restart);
        await StartedAsync(One);
    }

    [Fact]
    public async Task What_keeps_it_from_starting_is_said()
    {
        _trouble = new HeadlessRefusedException("There is no game.");
        await _supervisor.StartAsync(One, default);
        await Until(() => State(One) == HeadlessState.GivenUp);
        Assert.Equal("There is no game.", _supervisor.View(One.Id).Reason);

        _trouble = null;
        _place.WhyNot = "Not on this system.";
        await _supervisor.StartAsync(One, default);
        await Until(() => _supervisor.View(One.Id).Reason == "Not on this system.");
        Assert.Empty(_place.StartedOf(One.Id));
    }
}

/// <summary>Real programs on Windows.</summary>
public sealed class WindowsPlaceTests : IDisposable
{
    private readonly string _temp = Directory.CreateTempSubdirectory("headless-place-").FullName;
    private readonly HeadlessClient _client = new(Guid.NewGuid(), "6b37b5b5ee4db28cb827fef0",
        new HeadlessSettings("one", HeadlessPlaceKind.Windows, 25566, "10.0.0.5", true));
    private ILaunchedProcess? _started;

    private string Folder => Path.Combine(_temp, "client one");
    private IHeadlessPlace Place() => new WindowsPlace(_ => Folder, Path.Combine(_temp, "data"));

    public void Dispose()
    {
        _started?.Kill();
        for (var tries = 0; ; tries++)
            try
            {
                Directory.Delete(_temp, true);
                return;
            }
            catch (Exception e) when (tries < 50 && e is IOException or UnauthorizedAccessException)
            {
                Thread.Sleep(100);
            }
    }

    private static Task<T> Soon<T>(Task<T> task) => task.WaitAsync(TimeSpan.FromSeconds(10));

    private async Task<int> StartAsync(IHeadlessPlace place)
    {
        Directory.CreateDirectory(Folder);
        var configuration = new DirectoryInfo(AppContext.BaseDirectory).Parent!.Name;
        foreach (var file in Directory.GetFiles(Path.Combine(AppContext.BaseDirectory, "../../../../fake-spt/bin", configuration, "net10.0")))
            File.Copy(file, Path.Combine(Folder, Path.GetFileName(file) is "SPT.Server.exe" ? "EscapeFromTarkov.exe" : Path.GetFileName(file)), true);
        File.WriteAllText(Path.Combine(Folder, "behaviour"), "child arguments");
        _started = place.Start(_client, new Uri("https://127.0.0.1:6969"));
        for (var tries = 0; tries < 100 && !(File.Exists(Path.Combine(Folder, "child.txt")) && File.ReadAllText(Path.Combine(Folder, "child.txt")) != ""); tries++) await Task.Delay(100);
        return int.Parse(File.ReadAllText(Path.Combine(Folder, "child.txt")));
    }

    [WindowsFact]
    public async Task Ends_everything_it_started()
    {
        var place = Place();
        using var child = Process.GetProcessById(await StartAsync(place));
        await place.EndAsync(_client, default);
        await Soon(_started!.Exited);
        await child.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Null(Place().FindLeftover(_client));
    }

    [WindowsFact]
    public async Task Starts_the_game_as_a_headless_client()
    {
        await StartAsync(Place());
        Assert.Equal(["-batchmode", "-nographics", "-logfile", Path.Combine(Folder, "unity.log"), "-token=6b37b5b5ee4db28cb827fef0",
            "-config={'BackendUrl':'https://127.0.0.1:6969','Version':'live','MatchingVersion':'live'}"], File.ReadAllLines(Path.Combine(Folder, "arguments.txt")));
    }

    [WindowsFact]
    public async Task Finds_and_ends_one_left_by_a_crash()
    {
        await StartAsync(Place());
        var next = Place(); // As after a crash: it knows nothing but the file.
        Assert.Equal(_started!.Id, next.FindLeftover(_client)!.Id);
        await next.EndAsync(_client, default);
        await Soon(_started.Exited);
    }

    [WindowsFact]
    public void Shows_the_end_of_the_log()
    {
        Assert.Empty(Place().Log(_client));
        Directory.CreateDirectory(Path.Combine(Folder, "BepInEx"));
        using var held = new StreamWriter(new FileStream(Path.Combine(Folder, "BepInEx", "LogOutput.log"), FileMode.Create, FileAccess.Write, FileShare.Read));
        for (var i = 0; i < 20000; i++) held.WriteLine("line " + i);
        held.Flush();
        var log = Place().Log(_client);
        Assert.Equal("line 19999", log[^1]);
        Assert.InRange(log.Count, 100, 300);
    }
}
