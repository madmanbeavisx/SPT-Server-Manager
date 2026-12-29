using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json.Nodes;
using Manager.Core.Server;

namespace Manager.Tests;

public sealed class ServerTests : IDisposable
{
    private const string OriginalHttpJson = """
        {
          "ip": "127.0.0.1",
          "port": 6969,
          "backendIp": "127.0.0.1",
          "backendPort": 6969,
          "logRequests": true,
          "serverImagePathOverride": {},
          "webAuthenticationConfig": {
            "enabled": true,
            "requireCredentialsOnLocalhost": false,
            "defaultUser": { "username": "spt", "password": "spt", "isAdministrator": true }
          }
        }
        """;

    private static readonly TimeSpan Minute = TimeSpan.FromMinutes(1);

    private readonly string _temp = Directory.CreateTempSubdirectory().FullName;
    private readonly CancellationToken _ct = CancellationToken.None;
    private readonly FakeTime _time = new();
    private readonly FakeLauncher _launcher = new();
    private readonly FakeHealth _health = new();
    private readonly FakeSettings _settings = new();
    private readonly LogBuffer _log = new();
    private readonly ConcurrentQueue<string> _overlayLog = new();

    public ServerTests()
    {
        Directory.CreateDirectory(Pristine);
        Directory.CreateDirectory(Live);
    }

    public void Dispose() => Directory.Delete(_temp, true);

    private string Pristine => Path.Combine(_temp, "pristine");
    private string Live => Path.Combine(_temp, "SPT_Data", "configs");
    private string Data => Path.Combine(_temp, "data");
    private string Saved => Path.Combine(Data, "spt-settings.json");

    private SptServerProcess Server(IHealthProbe? health = null) =>
        new(new DockerSptControl(_launcher, _log, _time), health ?? _health, _log, _time, _settings);

    // ---- SPT process ----

    [Fact]
    public async Task SPT_that_is_left_from_before_is_taken_over_and_can_be_stopped()
    {
        var control = new LeftoverControl();
        var server = new SptServerProcess(control, _health, _log, _time, _settings);

        Assert.True(server.TakeOverLeftover());
        Assert.Equal(ServerState.Failed, server.State);
        await server.StartAsync(_ct);
        Assert.Equal(0, control.Starts);

        await Soon(server.StopAsync(_ct));
        Assert.Equal(ServerState.Stopped, server.State);
        Assert.False(server.TakeOverLeftover());
        await server.StartAsync(_ct);
        Assert.Equal(1, control.Starts);
    }

    [Fact]
    public async Task What_keeps_SPT_from_starting_is_told()
    {
        _settings.ApplyError = new IOException("Port 6969 is in use by another program.");
        var server = Server();

        await server.StartAsync(_ct);
        Assert.Contains("Port 6969 is in use", server.StartError);

        _settings.ApplyError = null;
        await server.StartAsync(_ct);
        Assert.Null(server.StartError);
    }

    [Fact]
    public void A_port_in_use_is_refused()
    {
        using var other = new TcpListener(IPAddress.Loopback, 0);
        other.Start();
        var port = ((IPEndPoint)other.LocalEndpoint).Port;

        Assert.Contains($"Port {port} is in use", Assert.Throws<IOException>(new FreePort(port).Apply).Message);
        other.Stop();
        new FreePort(port).Apply();
    }

    [Fact]
    public async Task Start_becomes_running_when_health_answers()
    {
        var server = Server();
        Assert.Equal(ServerState.Stopped, server.State);

        await server.StartAsync(_ct);
        Assert.Equal(ServerState.Starting, server.State);
        Assert.Null(server.RunningSince);
        Assert.Equal(["sudo /usr/local/bin/spt-ctl start"], _launcher.Calls);
        Assert.Equal(1, _settings.Applied);

        var waiting = server.WaitUntilHealthyAsync(Minute, _ct);
        await _time.TimerStarted(TimeSpan.FromSeconds(1));
        _health.Healthy = true;
        _time.Advance(TimeSpan.FromSeconds(1));

        Assert.True(await Soon(waiting));
        Assert.Equal(ServerState.Running, server.State);
        Assert.Equal(_time.GetUtcNow(), server.RunningSince);
    }

    [Fact]
    public async Task Tells_when_SPT_runs_without_its_mods_until_the_next_start()
    {
        var server = Server();
        _health.Healthy = true;
        await server.StartAsync(_ct);
        Assert.False(server.ModsRejected);

        _launcher.Spt.Emit("\u001b[31mErrors were found with mods, NO MODS WILL BE LOADED\u001b[0m");
        Assert.True(await Soon(server.WaitUntilHealthyAsync(Minute, _ct)));
        Assert.True(server.ModsRejected);

        _launcher.Spt.Exit(0);
        Assert.False(await Soon(server.WaitUntilHealthyAsync(Minute, _ct)));
        Assert.False(server.ModsRejected);
        await server.StartAsync(_ct);
        Assert.False(server.ModsRejected);
    }

    [Fact]
    public async Task Keeps_what_SPT_says_about_refused_mods_after_the_log_has_moved_on()
    {
        var server = Server();
        _health.Healthy = true;
        await server.StartAsync(_ct);
        _launcher.Spt.Emit("Started before the mods.");
        _launcher.Spt.Emit("ModLoader: loading: 2 server mods...\r");
        // SPT breaks its lines after 80 characters.
        _launcher.Spt.Emit("\u001b[31mMod: MadManBeavis-CommandoGuard requires: \r");
        _launcher.Spt.Emit("Fika to be installed.\u001b[0m\r");
        Assert.Null(server.RejectionReason);
        _launcher.Spt.Emit("Errors were found with mods, NO MODS WILL BE LOADED\r");
        for (var i = 0; i < 300; i++) _launcher.Spt.Emit($"Later line {i}");

        Assert.True(await Soon(server.WaitUntilHealthyAsync(Minute, _ct)));
        Assert.Equal("Mod: MadManBeavis-CommandoGuard requires: Fika to be installed.", server.RejectionReason);

        _launcher.Spt.Exit(0);
        Assert.False(await Soon(server.WaitUntilHealthyAsync(Minute, _ct)));
        Assert.Null(server.RejectionReason);
    }

    [Fact]
    public async Task A_very_long_reason_is_cut()
    {
        var server = Server();
        await server.StartAsync(_ct);
        _launcher.Spt.Emit("ModLoader: loading: 90 server mods...");
        for (var i = 0; i < 90; i++) _launcher.Spt.Emit($"Mod: Someone-Mod{i} requires: another.mod to be installed.");
        _launcher.Spt.Emit("Errors were found with mods, NO MODS WILL BE LOADED");

        Assert.StartsWith("Mod: Someone-Mod0 requires", server.RejectionReason);
        Assert.InRange(server.RejectionReason!.Length, 900, 1001);
        Assert.EndsWith("…", server.RejectionReason);
    }

    [Fact]
    public async Task Start_twice_starts_one_process()
    {
        var server = Server();

        await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => Task.Run(() => server.StartAsync(_ct))));
        await server.StartAsync(_ct);

        Assert.Single(_launcher.Calls);
        Assert.Equal(1, _settings.Applied);
    }

    [Fact]
    public async Task Unexpected_exit_is_failed()
    {
        var server = Server();
        await server.StartAsync(_ct);
        var waiting = server.WaitUntilHealthyAsync(Minute, _ct);
        _launcher.Spt.Emit("loading");
        _launcher.Spt.Emit("\u001b[31mfatal error\u001b[0m");

        _launcher.Spt.Exit(1);

        Assert.False(await Soon(waiting));
        Assert.Equal(ServerState.Failed, server.State);
        Assert.Null(server.RunningSince);
        Assert.Equal(["[manager] Starting SPT.", "loading", "fatal error"], server.Log.Take(3));
        Assert.StartsWith("[manager]", server.Log[^1]);
        Assert.Equal(1, _settings.Captured);
    }

    [Fact]
    public async Task Exit_after_running_is_failed_and_SPT_can_start_again()
    {
        var server = Server();
        _health.Healthy = true;
        await server.StartAsync(_ct);
        Assert.True(await Soon(server.WaitUntilHealthyAsync(Minute, _ct)));

        _launcher.Spt.Exit(0);

        Assert.False(await Soon(server.WaitUntilHealthyAsync(Minute, _ct)));
        Assert.Equal(ServerState.Failed, server.State);
        Assert.Equal(1, _settings.Captured);

        await server.StartAsync(_ct);
        Assert.Equal(2, _launcher.Calls.Count);
        Assert.True(await Soon(server.WaitUntilHealthyAsync(Minute, _ct)));
    }

    [Fact]
    public async Task Waiting_gives_up_at_the_limit_and_leaves_SPT_running()
    {
        var server = Server();
        await server.StartAsync(_ct);

        var waiting = server.WaitUntilHealthyAsync(TimeSpan.FromMinutes(3), _ct);
        await _time.TimerStarted(TimeSpan.FromMinutes(3));
        _time.Advance(TimeSpan.FromMinutes(3));

        Assert.False(await Soon(waiting));
        Assert.Equal(ServerState.Starting, server.State);
        Assert.False(_launcher.Spt.Ended);
    }

    [Fact]
    public async Task Stop_asks_first_then_kills_after_60_seconds()
    {
        var server = Server();
        _health.Healthy = true;
        await server.StartAsync(_ct);
        Assert.True(await Soon(server.WaitUntilHealthyAsync(Minute, _ct)));
        _launcher.OnCtl = verb =>
        {
            if (verb == "kill") _launcher.Spt.Exit(137);
            return 0;
        };

        var stopping = server.StopAsync(_ct);
        await _time.TimerStarted(TimeSpan.FromSeconds(60));
        Assert.Equal(ServerState.Stopping, server.State);
        _time.Advance(TimeSpan.FromSeconds(59));
        Assert.Equal(["sudo /usr/local/bin/spt-ctl start", "sudo /usr/local/bin/spt-ctl stop"], _launcher.Calls);
        _time.Advance(TimeSpan.FromSeconds(1));
        await Soon(stopping);

        Assert.Equal("sudo /usr/local/bin/spt-ctl kill", _launcher.Calls.Last());
        Assert.Equal(ServerState.Stopped, server.State);
        Assert.Equal(1, _settings.Captured);
    }

    [Fact]
    public async Task Stop_works_while_starting_and_needs_no_kill()
    {
        var server = Server();
        await server.StartAsync(_ct);
        var waiting = server.WaitUntilHealthyAsync(Minute, _ct);
        _launcher.ExitOnStop();

        await Soon(server.StopAsync(_ct));

        Assert.False(await Soon(waiting));
        Assert.Equal(ServerState.Stopped, server.State);
        Assert.Equal(2, _launcher.Calls.Count);
        Assert.Equal(1, _settings.Captured);
    }

    [Fact]
    public async Task Start_during_stop_waits_and_never_runs_two_processes()
    {
        var server = Server();
        await server.StartAsync(_ct);
        var first = _launcher.Spt;

        var stopping = server.StopAsync(_ct);
        var starting = server.StartAsync(_ct);
        var again = server.StopAsync(_ct);
        await _time.TimerStarted(TimeSpan.FromSeconds(60));
        Assert.False(starting.IsCompleted);
        Assert.Equal(2, _launcher.Calls.Count);
        _launcher.ExitOnStop();
        first.Exit(0);
        await Soon(Task.WhenAll(stopping, starting, again));

        Assert.Equal(1, _launcher.MostAlive);
    }

    [Fact]
    public async Task Stopping_when_nothing_runs_is_stopped_without_a_call()
    {
        var server = Server();
        await server.StopAsync(_ct);
        Assert.Equal(ServerState.Stopped, server.State);
        Assert.Empty(_launcher.Calls);
        Assert.Equal(0, _settings.Captured);

        await server.StartAsync(_ct);
        _launcher.Spt.Exit(1);
        await Soon(server.StopAsync(_ct));

        Assert.Equal(ServerState.Stopped, server.State);
        Assert.Single(_launcher.Calls);
        Assert.Equal(1, _settings.Captured);
    }

    [Fact]
    public async Task Start_that_cannot_run_is_failed_and_logged()
    {
        var server = Server();
        _launcher.FailStart = true;

        await server.StartAsync(_ct);

        Assert.Equal(ServerState.Failed, server.State);
        Assert.Contains("no sudo here", server.Log[^1]);
        Assert.False(await Soon(server.WaitUntilHealthyAsync(Minute, _ct)));
        Assert.Equal(0, _settings.Captured);

        _launcher.FailStart = false;
        await server.StartAsync(_ct);
        Assert.Equal(ServerState.Starting, server.State);
    }

    [Fact]
    public async Task Settings_that_cannot_be_applied_stop_the_start()
    {
        var server = Server();
        _settings.ApplyError = new InvalidDataException("http.json is broken");

        await server.StartAsync(_ct);

        Assert.Equal(ServerState.Failed, server.State);
        Assert.Contains("http.json is broken", server.Log[^1]);
        Assert.Empty(_launcher.Calls);
    }

    [Fact]
    public async Task Settings_that_cannot_be_saved_are_logged()
    {
        var server = Server();
        await server.StartAsync(_ct);
        _settings.CaptureError = new IOException("disk full");
        _launcher.ExitOnStop();

        await Soon(server.StopAsync(_ct));

        Assert.Equal(ServerState.Stopped, server.State);
        Assert.Contains(server.Log, line => line.Contains("disk full"));
    }

    [Fact]
    public async Task Failing_stop_and_kill_are_failed_and_no_second_SPT_starts()
    {
        var server = Server();
        await server.StartAsync(_ct);
        _launcher.OnCtl = _ => 1;

        var stopping = server.StopAsync(_ct);
        await _time.TimerStarted(TimeSpan.FromSeconds(60));
        _time.Advance(TimeSpan.FromSeconds(60));
        await _time.TimerStarted(TimeSpan.FromSeconds(10));
        _time.Advance(TimeSpan.FromSeconds(10));
        await Soon(stopping);

        Assert.Equal(ServerState.Failed, server.State);
        Assert.Contains(server.Log, line => line.Contains("spt-ctl stop failed"));
        Assert.Contains(server.Log, line => line.Contains("spt-ctl kill failed"));
        await server.StartAsync(_ct);
        Assert.Equal(3, _launcher.Calls.Count);

        _launcher.ExitOnStop();
        await Soon(server.StopAsync(_ct));
        Assert.Equal(ServerState.Stopped, server.State);
    }

    [Fact]
    public async Task Kill_is_sent_after_60_seconds_even_if_the_stop_helper_never_returns()
    {
        var server = Server();
        await server.StartAsync(_ct);
        _launcher.OnCtl = verb =>
        {
            if (verb == "stop") return null;
            _launcher.Spt.Exit(137);
            return 0;
        };

        var stopping = server.StopAsync(_ct);
        await _time.TimerStarted(TimeSpan.FromSeconds(60));
        _time.Advance(TimeSpan.FromSeconds(59));
        Assert.Equal(2, _launcher.Calls.Count);
        Assert.False(_launcher.Helpers[0].Killed);
        _time.Advance(TimeSpan.FromSeconds(1));
        await Soon(stopping);

        Assert.Equal("sudo /usr/local/bin/spt-ctl kill", _launcher.Calls.Last());
        Assert.True(_launcher.Helpers[0].Killed);
        Assert.Equal(ServerState.Stopped, server.State);
    }

    [Fact]
    public async Task Stop_returns_after_70_seconds_when_both_helpers_never_return()
    {
        var server = Server();
        await server.StartAsync(_ct);
        _launcher.OnCtl = _ => null;

        var stopping = server.StopAsync(_ct);
        await _time.TimerStarted(TimeSpan.FromSeconds(60));
        _time.Advance(TimeSpan.FromSeconds(60));
        await _time.TimerStarted(TimeSpan.FromSeconds(10));
        _time.Advance(TimeSpan.FromSeconds(10));
        await Soon(stopping);

        Assert.Equal(ServerState.Failed, server.State);
        Assert.All(_launcher.Helpers, helper => Assert.True(helper.Killed));
        Assert.Equal(2, _launcher.Helpers.Count);
    }

    [Fact]
    public async Task Stop_helper_still_running_after_SPT_ended_is_ended()
    {
        var server = Server();
        await server.StartAsync(_ct);
        _launcher.OnCtl = _ =>
        {
            _launcher.Spt.Exit(0);
            return null;
        };

        var stopping = server.StopAsync(_ct);
        await _time.TimerStarted(TimeSpan.FromSeconds(2));
        _time.Advance(TimeSpan.FromSeconds(2));
        await Soon(stopping);

        Assert.True(Assert.Single(_launcher.Helpers).Killed);
        Assert.Equal(ServerState.Stopped, server.State);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Probe_that_throws_while_SPT_ends_does_not_hang_anything(bool throwsFromCancel)
    {
        var server = Server(new ThrowingHealth(throwsFromCancel));
        await server.StartAsync(_ct);
        var waiting = server.WaitUntilHealthyAsync(Minute, _ct);

        _launcher.Spt.Exit(1);

        Assert.False(await Soon(waiting));
        Assert.Equal(ServerState.Failed, server.State);
        await Soon(server.StartAsync(_ct));
        _launcher.ExitOnStop();
        await Soon(server.StopAsync(_ct));
        Assert.Equal(ServerState.Stopped, server.State);
    }

    // ---- Log ----

    [Fact]
    public void Log_keeps_200_lines_without_colour_codes()
    {
        for (var i = 1; i <= 250; i++) _log.Add($"\u001b[32mline\u001b[0m \u001b[1;38;5;200m{i}\u001b[m\r");

        Assert.Equal(Enumerable.Range(51, 200).Select(i => $"line {i}"), _log.Lines);
    }

    [Fact]
    public void Log_leaves_out_the_managers_own_questions()
    {
        _log.Add("\x1B[36m[Client Request] /fika/api/players\x1B[0m");
        _log.Add("[Client Request] /fika/api/headless\r");
        _log.Add("[Client Request] /client/game/start");
        Assert.Equal(["[Client Request] /client/game/start"], _log.Lines);
    }

    [Fact]
    public void Log_cuts_long_lines_and_marks_the_managers_own()
    {
        _log.Add(new string('x', 5000));
        _log.AddFromManager("hello");

        Assert.Equal(2000, _log.Lines[0].Length);
        Assert.Equal("[manager] hello", _log.Lines[1]);
    }

    [Fact]
    public async Task Log_can_be_written_and_read_at_once()
    {
        var writers = Enumerable.Range(0, 4).Select(_ => Task.Run(() =>
        {
            for (var i = 0; i < 2000; i++) _log.Add("x");
        }));
        var reader = Task.Run(() =>
        {
            for (var i = 0; i < 500; i++) Assert.All(_log.Lines, line => Assert.Equal("x", line));
        });

        await Task.WhenAll([.. writers, reader]);
        Assert.Equal(200, _log.Lines.Count);
    }

    // ---- Real launcher and health check ----

    [Fact]
    public async Task Launched_process_has_no_input_and_no_manager_password()
    {
        var before = Environment.GetEnvironmentVariable("MANAGER_PASSWORD");
        Environment.SetEnvironmentVariable("MANAGER_PASSWORD", "not-for-children");
        try
        {
            var lines = new ConcurrentQueue<string>();
            var process = OperatingSystem.IsWindows()
                ? new ProcessLauncher().Start("cmd.exe", "/c", "set /p x= & set & echo oops 1>&2 & exit 3")
                : new ProcessLauncher().Start("/bin/sh", "-c", "read x; env; echo oops >&2; exit 3");
            var output = process.ReadOutputAsync(lines.Enqueue);

            Assert.Equal(3, await Soon(process.Exited));
            await Soon(output);

            Assert.Contains(lines, line => line.StartsWith("PATH=", StringComparison.OrdinalIgnoreCase));
            Assert.Contains(lines, line => line.Trim() == "oops");
            Assert.DoesNotContain(lines, line => line.Contains("not-for-children"));
        }
        finally
        {
            Environment.SetEnvironmentVariable("MANAGER_PASSWORD", before);
        }
    }

    [Fact]
    public async Task Launched_process_can_be_ended()
    {
        var process = OperatingSystem.IsWindows()
            ? new ProcessLauncher().Start("ping.exe", "-n", "60", "127.0.0.1")
            : new ProcessLauncher().Start("/bin/sh", "-c", "sleep 60");

        process.Kill();

        Assert.NotEqual(0, await Soon(process.Exited));
        process.Kill(); // Ending an ended process is fine.
    }

    [Theory]
    [InlineData("200 OK", 0, true)]
    [InlineData("200 OK", 1_000_000_000_000, true)] // What the answer holds is never read, so a mod cannot fill the memory.
    [InlineData("503 Service Unavailable", 0, false)]
    [InlineData("302 Found\r\nLocation: https://example.invalid/", 0, false)]
    public async Task Health_check_accepts_SPTs_own_certificate(string status, long length, bool healthy)
    {
        using var certificate = SelfSigned();
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        var serving = Task.Run(async () =>
        {
            using var client = await listener.AcceptTcpClientAsync();
            await using var tls = new SslStream(client.GetStream());
            await tls.AuthenticateAsServerAsync(certificate);
            using var reader = new StreamReader(tls, leaveOpen: true);
            var request = await reader.ReadLineAsync();
            while (!string.IsNullOrEmpty(await reader.ReadLineAsync())) { }
            await tls.WriteAsync(Encoding.ASCII.GetBytes($"HTTP/1.1 {status}\r\nContent-Length: {length}\r\nConnection: close\r\n\r\n"));
            return request;
        });
        using var probe = new SptHealthProbe(port);

        Assert.Equal(healthy, await Soon(probe.IsHealthyAsync(_ct)));
        Assert.Equal("GET /health HTTP/1.1", await Soon(serving));
    }

    [Fact]
    public async Task Health_check_says_no_when_nothing_listens()
    {
        int port;
        using (var listener = new TcpListener(IPAddress.Loopback, 0))
        {
            listener.Start();
            port = ((IPEndPoint)listener.LocalEndpoint).Port;
        }
        using var probe = new SptHealthProbe(port);

        Assert.False(await Soon(probe.IsHealthyAsync(_ct)));
    }

    // ---- Kept settings ----

    private ConfigOverlay Overlay() => new(Pristine, Live, Saved, _overlayLog.Enqueue);

    private void Original(string name, string json) => File.WriteAllText(Path.Combine(Pristine, name), json);
    private void Edit(string name, string json) => File.WriteAllText(Path.Combine(Live, name), json);
    private string Text(string name) => File.ReadAllText(Path.Combine(Live, name));
    private JsonNode Json(string name) => JsonNode.Parse(Text(name))!;

    private static void Same(string expected, JsonNode actual) =>
        Assert.True(JsonNode.DeepEquals(JsonNode.Parse(expected), actual), actual.ToJsonString());

    /// <summary>Both sides hold the original, as in a new container.</summary>
    private void Shipped(string name, string json)
    {
        Original(name, json);
        Edit(name, json);
    }

    private void NewContainer()
    {
        Directory.Delete(Live, true);
        Directory.CreateDirectory(Live);
        foreach (var file in Directory.GetFiles(Pristine)) File.Copy(file, Path.Combine(Live, Path.GetFileName(file)));
    }

    [Fact]
    public void Overlay_keeps_only_changed_values()
    {
        Shipped("bot.json", """{ "a": { "changed": 1, "other": 2 }, "b": "x" }""");
        Overlay().Apply();
        Edit("bot.json", """{ "a": { "changed": 10, "other": 2 }, "b": "x" }""");
        Overlay().Capture();

        Original("bot.json", """{ "a": { "changed": 1, "other": 3 }, "b": "y", "new": true }""");
        NewContainer();
        Overlay().Apply();

        Same("""{ "a": { "changed": 10, "other": 3 }, "b": "y", "new": true }""", Json("bot.json"));
    }

    [Fact]
    public void Overlay_handles_lists_and_removed_keys()
    {
        Shipped("bot.json", """{ "list": [1, 2, 3], "gone": 1, "empty": 5, "kept": { "x": 1 } }""");
        Overlay().Apply();
        Edit("bot.json", """{ "list": [1, 9], "empty": null, "kept": { "x": 1, "added": { "y": 2 } } }""");
        Overlay().Capture();

        Original("bot.json", """{ "list": [1, 2, 3, 4], "gone": 2, "empty": 6, "kept": { "x": 1 } }""");
        NewContainer();
        Overlay().Apply();

        Same("""{ "list": [1, 9], "empty": null, "kept": { "x": 1, "added": { "y": 2 } } }""", Json("bot.json"));
    }

    [Fact]
    public void Overlay_skips_http_json()
    {
        Shipped("http.json", """{ "ip": "a" }""");
        Shipped("bot.json", """{ "v": 1 }""");
        Edit("http.json", """{ "ip": "b" }""");
        Edit("bot.json", """{ "v": 2 }""");

        Overlay().Capture();

        var saved = File.ReadAllText(Saved);
        Assert.Contains("bot.json", saved);
        Assert.DoesNotContain("http.json", saved);
    }

    [Fact]
    public void Formatting_is_not_a_change_and_unchanged_files_are_not_rewritten()
    {
        Original("bot.json", """{ "v": 1.0, "s": "é+" }""");
        const string edited = "// mine\n{\n  \"s\": \"\\u00e9+\",\n  \"v\": 1,\n}";
        Edit("bot.json", edited);
        Overlay().Capture();
        Assert.DoesNotContain("bot.json", File.ReadAllText(Saved));

        Overlay().Apply();

        Assert.Equal(edited, Text("bot.json"));
    }

    [Fact]
    public void Files_on_one_side_only_are_left_alone()
    {
        Original("old.json", """{ "v": 1 }""");
        Edit("mod.json", """{ "v": 1 }""");

        Overlay().Capture();
        Overlay().Apply();

        Same("""{ "v": 1 }""", Json("old.json")); // Missing, so made again.
        Assert.Equal("""{ "v": 1 }""", Text("mod.json"));
        Assert.DoesNotContain("json\":", File.ReadAllText(Saved));
    }

    [Theory]
    [InlineData("{ broken")]
    [InlineData("""{ "v": 1, "v": 2 }""")]
    public void Broken_file_keeps_what_was_saved_and_the_others_go_on(string broken)
    {
        Shipped("bot.json", """{ "v": 1 }""");
        Shipped("core.json", """{ "v": 1 }""");
        Overlay().Apply();
        Edit("bot.json", """{ "v": 2 }""");
        Overlay().Capture();
        Overlay().Apply();
        Edit("bot.json", broken);
        Edit("core.json", """{ "v": 3 }""");

        Overlay().Capture();
        Assert.Contains(_overlayLog, line => line.Contains("bot.json"));
        Overlay().Apply();

        Same("""{ "v": 2 }""", Json("bot.json"));
        Same("""{ "v": 3 }""", Json("core.json"));
    }

    [Theory]
    [InlineData("{ broken")]
    [InlineData("null")]
    [InlineData("""{ "bot.json": null }""")]
    [InlineData("""{ "bot.json": [ null ] }""")]
    [InlineData("""{ "bot.json": [ { "path": [ null ], "removed": true } ] }""")]
    public void Broken_saved_file_is_set_aside_and_live_settings_survive(string broken)
    {
        Shipped("bot.json", """{ "v": 1 }""");
        Edit("bot.json", """{ "v": 2 }""");
        Directory.CreateDirectory(Data);
        File.WriteAllText(Saved, broken);

        Overlay().Apply();

        Same("""{ "v": 2 }""", Json("bot.json"));
        var aside = Assert.Single(Directory.GetFiles(Data, "spt-settings.json.broken-*"));
        Assert.Equal(broken, File.ReadAllText(aside));
        Assert.NotEmpty(_overlayLog);

        // The next Capture saves the settings again.
        Overlay().Capture();
        NewContainer();
        Overlay().Apply();
        Same("""{ "v": 2 }""", Json("bot.json"));
    }

    [Theory]
    [InlineData("""{ "other": 1 }""")]
    [InlineData("""{ "a": 5 }""")]
    public void Change_that_no_longer_fits_is_skipped_and_kept(string newer)
    {
        const string old = """{ "a": { "v": 1 } }""";
        Shipped("bot.json", old);
        Overlay().Apply();
        Edit("bot.json", """{ "a": { "v": 2 } }""");
        Overlay().Capture();

        Original("bot.json", newer);
        NewContainer();
        Overlay().Apply();
        Same(newer, Json("bot.json"));
        Overlay().Capture();

        Original("bot.json", old);
        NewContainer();
        Overlay().Apply();
        Same("""{ "a": { "v": 2 } }""", Json("bot.json"));
    }

    [Theory]
    // A number became an object.
    [InlineData("""{"v":5}""", """{"v":10}""", """{"v":{"min":1,"max":5}}""", null)]
    // The new version dropped the key.
    [InlineData("""{"v":5,"k":1}""", """{"v":10,"k":1}""", """{"k":1}""", null)]
    // A key the admin added, still not shipped.
    [InlineData("""{"k":1}""", """{"k":1,"mine":2}""", """{"k":3}""", """{"k":3,"mine":2}""")]
    // A key the admin added, now shipped.
    [InlineData("""{"k":1}""", """{"k":1,"mine":2}""", """{"k":1,"mine":3}""", null)]
    // Set to null by the admin.
    [InlineData("""{"v":5}""", """{"v":null}""", """{"v":6}""", """{"v":null}""")]
    // Was null, and is a number now.
    [InlineData("""{"v":null}""", """{"v":7}""", """{"v":8}""", null)]
    // True and false are one kind.
    [InlineData("""{"v":false}""", """{"v":null}""", """{"v":true}""", """{"v":null}""")]
    // A removed key that became something else.
    [InlineData("""{"v":1,"k":1}""", """{"k":1}""", """{"v":"x","k":1}""", null)]
    public void Change_is_made_only_while_the_original_has_the_same_kind(
        string old, string admin, string newer, string? expected)
    {
        Shipped("bot.json", old);
        Overlay().Apply();
        Edit("bot.json", admin);
        Overlay().Capture();

        Original("bot.json", newer);
        NewContainer();
        Overlay().Apply();
        Same(expected ?? newer, Json("bot.json"));
        Overlay().Capture();

        // Kept for a version it fits.
        Original("bot.json", old);
        NewContainer();
        Overlay().Apply();
        Same(admin, Json("bot.json"));
    }

    [Theory]
    [InlineData("{ broken", false)]
    [InlineData("{ broken", true)]
    [InlineData(null, false)]
    [InlineData(null, true)]
    public void Unusable_live_file_is_made_again(string? content, bool changed)
    {
        Shipped("bot.json", """{ "v": 1, "w": 1 }""");
        Overlay().Apply();
        if (changed) Edit("bot.json", """{ "v": 2, "w": 1 }""");
        Overlay().Capture();
        if (content is null) File.Delete(Path.Combine(Live, "bot.json"));
        else Edit("bot.json", content);

        Overlay().Apply();

        Same(changed ? """{ "v": 2, "w": 1 }""" : """{ "v": 1, "w": 1 }""", Json("bot.json"));
        Assert.Contains(_overlayLog, line => line.Contains("bot.json"));
    }

    [Fact]
    public void Folder_in_the_place_of_a_file_is_moved_aside()
    {
        Shipped("bot.json", """{ "v": 1 }""");
        File.Delete(Path.Combine(Live, "bot.json"));
        Directory.CreateDirectory(Path.Combine(Live, "bot.json"));
        File.WriteAllText(Path.Combine(Live, "bot.json", "inside"), "kept");

        Overlay().Apply();

        Same("""{ "v": 1 }""", Json("bot.json"));
        var aside = Assert.Single(Directory.GetDirectories(Live));
        Assert.Equal("kept", File.ReadAllText(Path.Combine(aside, "inside")));
    }

    [Fact]
    public void Setting_put_back_to_the_original_is_forgotten()
    {
        Shipped("bot.json", """{ "v": 1 }""");
        Overlay().Apply();
        Edit("bot.json", """{ "v": 2 }""");
        Overlay().Capture();
        Overlay().Apply();
        Edit("bot.json", """{ "v": 1 }""");
        Overlay().Capture();

        Original("bot.json", """{ "v": 7 }""");
        NewContainer();
        Overlay().Apply();

        Same("""{ "v": 7 }""", Json("bot.json"));
    }

    [Fact]
    public void Changes_of_a_cut_off_run_are_saved_before_the_next_start()
    {
        Shipped("bot.json", """{ "v": 1 }""");
        Overlay().Apply();
        Edit("bot.json", """{ "v": 2 }""");

        // No Capture: the container was cut off.
        Overlay().Apply();

        Assert.Contains("bot.json", File.ReadAllText(Saved));
        Same("""{ "v": 2 }""", Json("bot.json"));
    }

    [LinuxFact]
    public void Links_and_special_files_are_replaced_and_never_opened()
    {
        string[] names = ["linked.json", "pipe.json", "folderlink.json", "bot.json"];
        foreach (var name in names) Shipped(name, """{ "v": 1 }""");
        Overlay().Apply();
        foreach (var name in names) Edit(name, """{ "v": 2 }""");
        Overlay().Capture();

        var secret = Path.Combine(_temp, "secret");
        File.WriteAllText(secret, """{ "v": "secret" }""");
        var outside = Directory.CreateDirectory(Path.Combine(_temp, "outside")).FullName;
        foreach (var name in names) File.Delete(Path.Combine(Live, name));
        File.CreateSymbolicLink(Path.Combine(Live, "linked.json"), secret);
        MakePipe(Path.Combine(Live, "pipe.json"));
        Directory.CreateSymbolicLink(Path.Combine(Live, "folderlink.json"), outside);
        Edit("bot.json", """{ "v": 3 }""");

        Run(() => { Overlay().Capture(); Overlay().Apply(); });

        foreach (var name in names.Take(3))
        {
            Assert.Null(new FileInfo(Path.Combine(Live, name)).LinkTarget);
            Same("""{ "v": 2 }""", Json(name));
            Assert.Contains(_overlayLog, line => line.Contains(name));
        }
        Same("""{ "v": 3 }""", Json("bot.json"));
        Assert.Equal("""{ "v": "secret" }""", File.ReadAllText(secret));
        Assert.Empty(Directory.GetFileSystemEntries(outside));
        Assert.DoesNotContain("secret", File.ReadAllText(Saved));
    }

    [LinuxFact]
    public void Pipe_as_the_marker_does_not_hang()
    {
        Shipped("bot.json", """{ "v": 1 }""");
        MakePipe(Path.Combine(Live, ".manager-applied"));

        Run(() => Overlay().Apply());

        Assert.True(File.Exists(Path.Combine(Live, ".manager-applied")));
    }

    private static void MakePipe(string path)
    {
        using var mkfifo = Process.Start("mkfifo", [path]);
        mkfifo.WaitForExit();
        Assert.Equal(0, mkfifo.ExitCode);
    }

    private static void Run(Action action) => Assert.True(Task.Run(action).Wait(TimeSpan.FromSeconds(10)), "It hung.");

    // ---- http.json and the panel password ----

    private SptSettings Settings(string? backendIp = null) => new(Live, Pristine, Data, backendIp, _overlayLog.Enqueue);

    [Theory]
    [InlineData(null, "0.0.0.0")]
    [InlineData("", "0.0.0.0")]
    [InlineData("192.168.1.20", "192.168.1.20")]
    public void Http_json_is_safe(string? backendIp, string expected)
    {
        Edit("http.json", OriginalHttpJson);

        Settings(backendIp).WriteHttpJson();

        var password = Settings().PanelStartPassword;
        Assert.Matches("^[A-Za-z0-9]{20}$", password);
        var wanted = JsonNode.Parse(OriginalHttpJson)!;
        wanted["ip"] = "0.0.0.0";
        wanted["port"] = 6969;
        wanted["backendIp"] = expected;
        wanted["webAuthenticationConfig"]!["requireCredentialsOnLocalhost"] = true;
        wanted["webAuthenticationConfig"]!["defaultUser"]!["password"] = password;
        Same(wanted.ToJsonString(), Json("http.json"));

        // A new container and a restarted manager: same password.
        Edit("http.json", OriginalHttpJson);
        Settings(backendIp).WriteHttpJson();
        Same(wanted.ToJsonString(), Json("http.json"));
    }

    [Fact]
    public void Panel_password_is_random()
    {
        var first = Settings().PanelStartPassword;
        Directory.Delete(Data, true);

        Assert.NotEqual(first, Settings().PanelStartPassword);
    }

    [Theory]
    [InlineData("{ broken")]
    [InlineData("[]")]
    [InlineData(null)]
    public void Unusable_http_json_is_made_again_from_the_original(string? content)
    {
        Original("http.json", OriginalHttpJson);
        if (content is not null) Edit("http.json", content);

        Settings().WriteHttpJson();

        Assert.Equal("0.0.0.0", (string?)Json("http.json")["ip"]);
        Assert.Equal(6969, (int?)Json("http.json")["backendPort"]);
        Assert.Equal(Settings().PanelStartPassword,
            (string?)Json("http.json")["webAuthenticationConfig"]!["defaultUser"]!["password"]);
        Assert.Contains(_overlayLog, line => line.Contains("http.json"));
    }

    [Theory]
    [InlineData("{ broken")]
    [InlineData(null)]
    public void Http_json_without_a_usable_original_is_reported(string? original)
    {
        if (original is not null) Original("http.json", original);
        Edit("http.json", "{ broken");

        var error = Assert.Throws<InvalidDataException>(() => Settings().WriteHttpJson());

        Assert.Contains("http.json", error.Message);
    }

    [LinuxFact]
    public void Panel_password_is_only_for_the_managers_user()
    {
        _ = Settings().PanelStartPassword;

        var file = Assert.Single(Directory.GetFiles(Data));
#pragma warning disable CA1416 // Linux only.
        Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(file));
#pragma warning restore CA1416
    }

    [LinuxFact]
    public void Linked_http_json_is_replaced_and_its_target_left_alone()
    {
        Original("http.json", OriginalHttpJson);
        var target = Path.Combine(_temp, "target");
        File.WriteAllText(target, OriginalHttpJson);
        File.CreateSymbolicLink(Path.Combine(Live, "http.json"), target);

        Settings().WriteHttpJson();

        Assert.Equal(OriginalHttpJson, File.ReadAllText(target));
        Assert.Null(new FileInfo(Path.Combine(Live, "http.json")).LinkTarget);
        Assert.Equal("0.0.0.0", (string?)Json("http.json")["ip"]);
    }

    // ---- Helpers and fakes ----

    private static Task<T> Soon<T>(Task<T> task) => task.WaitAsync(TimeSpan.FromSeconds(10));
    private static Task Soon(Task task) => task.WaitAsync(TimeSpan.FromSeconds(10));

    internal static X509Certificate2 SelfSigned()
    {
        using var key = RSA.Create(2048);
        var request = new CertificateRequest("CN=SPT", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        using var created = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(1));
        // Windows cannot serve TLS with a key that only lives in memory.
        return X509CertificateLoader.LoadPkcs12(created.Export(X509ContentType.Pfx), null);
    }

    private sealed class FakeProcess : ILaunchedProcess
    {
        private readonly TaskCompletionSource<int> _exit = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _closed = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private Action<string> _line = _ => { };

        public Task<int> Exited => _exit.Task;
        public int Id => 1;
        public bool Killed { get; private set; }

        public void Kill()
        {
            Killed = true;
            Exit(137);
        }
        public bool Ended => _exit.Task.IsCompleted;

        public Task ReadOutputAsync(Action<string> line)
        {
            _line = line;
            return _closed.Task;
        }

        public void Emit(string line) => _line(line);

        public void Exit(int code)
        {
            _closed.TrySetResult();
            _exit.TrySetResult(code);
        }
    }

    private sealed class FakeLauncher : IProcessLauncher
    {
        private readonly List<FakeProcess> _started = [];

        public ConcurrentQueue<string> Calls { get; } = new();
        public FakeProcess Spt => _started[^1];
        public int MostAlive { get; private set; }
        public bool FailStart { get; set; }

        public List<FakeProcess> Helpers { get; } = [];

        /// <summary>What a stop or kill call does. Returns its exit code, or null if it never returns.</summary>
        public Func<string, int?> OnCtl { get; set; } = _ => 0;

        public void ExitOnStop() => OnCtl = _ =>
        {
            Spt.Exit(0);
            return 0;
        };

        public ILaunchedProcess Start(string file, params string[] args)
        {
            var process = new FakeProcess();
            if (args[^1] == "start")
            {
                if (FailStart) throw new InvalidOperationException("no sudo here");
                Calls.Enqueue(string.Join(' ', [file, .. args]));
                _started.Add(process);
                MostAlive = Math.Max(MostAlive, _started.Count(p => !p.Ended));
            }
            else
            {
                Calls.Enqueue(string.Join(' ', [file, .. args]));
                Helpers.Add(process);
                if (OnCtl(args[^1]) is { } code) process.Exit(code);
            }
            return process;
        }
    }

    private sealed class LeftoverControl : ISptControl
    {
        private FakeProcess? _leftover = new();
        public int Starts { get; private set; }

        public ILaunchedProcess Start()
        {
            Starts++;
            return new FakeProcess();
        }

        public ILaunchedProcess? FindLeftover() => _leftover;

        public Task AskToStopAsync(CancellationToken giveUp)
        {
            _leftover?.Exit(0);
            _leftover = null;
            return Task.CompletedTask;
        }

        public Task KillAsync(CancellationToken giveUp) => Task.CompletedTask;
    }

    private sealed class FakeHealth : IHealthProbe
    {
        public volatile bool Healthy;

        public Task<bool> IsHealthyAsync(CancellationToken ct) => Task.FromResult(Healthy);
    }

    /// <summary>Breaks when it is told to give up.</summary>
    private sealed class ThrowingHealth(bool fromCancel) : IHealthProbe
    {
        public Task<bool> IsHealthyAsync(CancellationToken ct)
        {
            var answer = new TaskCompletionSource<bool>();
            ct.Register(() =>
            {
                if (fromCancel) throw new InvalidOperationException("cancel broke");
                answer.TrySetException(new InvalidOperationException("probe broke"));
            });
            return answer.Task;
        }
    }

    private sealed class FakeSettings : IServerSettings
    {
        public int Applied { get; private set; }
        public int Captured { get; private set; }
        public Exception? ApplyError { get; set; }
        public Exception? CaptureError { get; set; }

        public void Apply()
        {
            if (ApplyError is not null) throw ApplyError;
            Applied++;
        }

        public void Capture()
        {
            if (CaptureError is not null) throw CaptureError;
            Captured++;
        }
    }
}
