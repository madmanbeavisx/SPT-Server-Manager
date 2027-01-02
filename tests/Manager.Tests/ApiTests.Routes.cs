using System.IO.Compression;
using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using Manager.Core.Forge;
using Manager.Core.Mods;
using Manager.Core.Server;
using Manager.Web;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace Manager.Tests;

public sealed partial class ApiTests
{
    private static void ClientFile(ManagerApp app, int id, string path)
    {
        var file = Path.Combine(app.Paths.ClientFiles(id), path);
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        File.WriteAllText(file, "content of " + path);
    }

    private static string? Text(JsonElement json, string name) => json.GetProperty(name).GetString();

    private static string[] Names(JsonElement json) => json.EnumerateObject().Select(p => p.Name).ToArray();

    private static JsonElement[] Items(JsonElement json, string name) => json.GetProperty(name).EnumerateArray().ToArray();

    private static async Task<string> PlanIdAsync(ManagerApp app, string kind, params int[] modIds)
    {
        var answer = await app.PostAsync("plan", new { kind, modIds });
        Assert.True(answer.Code == HttpStatusCode.OK, answer.Json.ToString());
        return Text(answer.Json, "id")!;
    }

    /// <summary>Holds up a call to the Forge until told otherwise, or until it is cancelled.</summary>
    private sealed class Hold
    {
        private readonly TaskCompletionSource _reached = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _release = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task Reached => _reached.Task.WaitAsync(TimeSpan.FromSeconds(20));
        public void Release() => _release.TrySetResult();
        public Task WaitAsync(CancellationToken ct)
        {
            _reached.TrySetResult();
            return _release.Task.WaitAsync(ct);
        }
    }

    // ---- Status and startup ----

    [Fact]
    public async Task Status_has_what_the_page_needs()
    {
        var app = await App().WithFika().SignedInAsync();

        var status = await app.StatusAsync();

        Assert.Equal(["state", "runningSince", "sptVersion", "fikaVersion", "busy", "step", "lastError", "panelPassword", "packCode", "modsRejected", "rejectionReason", "managerVersion", "sptUpdate", "queueRevision", "raid"], Names(status));
        Assert.Equal(("running", "5.0.0", "3.0.0"), (Text(status, "state"), Text(status, "sptVersion"), Text(status, "fikaVersion")));
        Assert.Equal(new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero), status.GetProperty("runningSince").GetDateTimeOffset());
        Assert.Equal((null, null), (Text(status, "step"), Text(status, "lastError")));
        Assert.Equal(20, Text(status, "panelPassword")!.Length);
        Assert.Equal(43, Text(status, "packCode")!.Length);
    }

    [Theory]
    [InlineData(ServerState.Stopped, "stopped")]
    [InlineData(ServerState.Starting, "starting")]
    [InlineData(ServerState.Stopping, "stopping")]
    [InlineData(ServerState.Failed, "failed")]
    public async Task States_are_lower_case(ServerState state, string text)
    {
        var app = await App().WithFika().SignedInAsync();
        app.Spt.State = state;

        Assert.Equal(text, Text(await app.StatusAsync(), "state"));
    }

    [Fact]
    public async Task First_start_installs_Fika_then_starts_SPT()
    {
        var app = App();
        app.Forge.WithFika();
        app.Forge.Down = true;
        await app.SignedInAsync();

        var failed = await app.StatusAsync();
        Assert.Contains("The Forge can't be reached.", Text(failed, "lastError"));
        Assert.Equal(("stopped", null), (Text(failed, "state"), Text(failed, "fikaVersion")));
        Assert.Empty(app.Spt.Calls);
        var refused = await app.PostAsync("server/start");
        Assert.Equal(HttpStatusCode.Conflict, refused.Code);
        Assert.Contains("Fika", refused.Message);

        app.Forge.Down = false;
        var hold = new Hold();
        app.Forge.OnDownload = hold.WaitAsync;
        Assert.Equal("{}", (await app.PostAsync("fika/retry")).Json.ToString());
        await hold.Reached;
        var working = await app.StatusAsync();
        Assert.True(working.GetProperty("busy").GetBoolean());
        Assert.StartsWith("Downloading", Text(working, "step"));
        Assert.Null(Text(working, "lastError"));
        Assert.Equal(HttpStatusCode.Conflict, (await app.PostAsync("fika/retry")).Code);
        hold.Release();

        var done = await app.IdleAsync();
        Assert.Equal(("running", "3.0.0", null), (Text(done, "state"), Text(done, "fikaVersion"), Text(done, "lastError")));
        Assert.Equal(["stop", "start"], app.Spt.Calls); // A server mod is only changed after a stop.
        Assert.True(File.Exists(Path.Combine(app.Paths.UserMods, "fika-server", "fika.dll")));
        var again = await app.PostAsync("fika/retry");
        Assert.Equal((HttpStatusCode.Conflict, "Fika is already installed."), (again.Code, again.Message));
    }

    [Fact]
    public async Task Page_works_while_Fika_is_being_installed()
    {
        var app = App();
        var hold = new Hold();
        app.Forge.WithFika().OnDownload = hold.WaitAsync;
        await app.SignedInAsync(settled: false);
        await hold.Reached;

        var status = await app.StatusAsync();
        Assert.True(status.GetProperty("busy").GetBoolean());
        Assert.StartsWith("Downloading", Text(status, "step"));
        Assert.Null(Text(status, "fikaVersion"));
        foreach (var button in new[] { "start", "stop", "restart" })
            Assert.Equal(HttpStatusCode.Conflict, (await app.PostAsync("server/" + button)).Code);
        Assert.Equal(HttpStatusCode.OK, (await app.SendAsync(new HttpRequestMessage(HttpMethod.Get, "/healthz"))).Code);

        hold.Release();
        Assert.Equal("running", Text(await app.IdleAsync(), "state"));
    }

    [Fact]
    public async Task Half_of_Fika_is_completed()
    {
        var app = App();
        app.Store.Save([ManagerApp.Fika(FikaServer, "3.0.0")]);
        app.Forge.WithFika();
        await app.SignedInAsync();

        Assert.Equal("3.0.0", Text(await app.StatusAsync(), "fikaVersion"));
        Assert.Equal(2, app.Store.Load().Count);
    }

    [Fact]
    public async Task Failed_recovery_starts_nothing_and_is_shown()
    {
        var app = App().WithFika(Installed(1, "One"));
        File.WriteAllText(app.Paths.ChangeJson, JsonSerializer.Serialize(new { Backup = Path.Combine(app.Paths.Backups, "gone"), ClientOnly = false }));
        await app.SignedInAsync();

        var status = await app.StatusAsync();
        var error = Text(status, "lastError")!;
        Assert.Contains("could not be put back", error);
        Assert.Contains("gone", error);
        Assert.DoesNotContain(_temp, error);
        Assert.Equal("stopped", Text(status, "state"));
        Assert.Empty(app.Spt.Calls);
        Assert.Equal(HttpStatusCode.OK, (await app.GetAsync("mods")).Code);

        foreach (var (path, body) in new (string, object)[]
        {
            ("server/start", new { }), ("server/restart", new { }), ("fika/retry", new { }),
            ("plan", new { kind = "remove", modIds = new[] { 1 } }), ("apply", new { planId = Guid.NewGuid() }),
        })
        {
            var refused = await app.PostAsync(path, body);
            Assert.Equal(HttpStatusCode.Conflict, refused.Code);
            Assert.Equal("The last undo is not finished. Restart the manager to try it again.", refused.Message);
        }
        Assert.Empty(app.Spt.Calls);
        Assert.Equal(HttpStatusCode.OK, (await app.PostAsync("server/stop")).Code);
    }

    [Fact]
    public async Task Failed_recovery_with_Fika_missing_installs_nothing()
    {
        var app = App();
        app.Forge.WithFika();
        Directory.CreateDirectory(app.Paths.DataDir);
        File.WriteAllText(app.Paths.ChangeJson, "damaged");
        await app.SignedInAsync();

        Assert.NotNull(Text(await app.StatusAsync(), "lastError"));
        Assert.Empty(app.Store.Load());
        Assert.False(Directory.Exists(app.Paths.Downloads));
    }

    [Fact]
    public async Task Unreadable_mod_list_starts_nothing_and_is_shown()
    {
        var app = App();
        Directory.CreateDirectory(app.Paths.DataDir);
        File.WriteAllText(app.Paths.ModsJson, "damaged");
        await app.SignedInAsync();

        Assert.Contains("mods.json", Text(await app.StatusAsync(), "lastError"));
        Assert.Empty(app.Spt.Calls);
        var mods = await app.GetAsync("mods");
        Assert.Equal(HttpStatusCode.InternalServerError, mods.Code);
        Assert.Contains("mods.json", mods.Message);
        Assert.Equal(HttpStatusCode.InternalServerError, (await app.PostAsync("server/start")).Code);
        Assert.Empty(app.Spt.Calls);
    }

    [Fact]
    public async Task Pack_is_made_at_startup_and_trouble_with_it_stops_nothing()
    {
        var app = App().WithFika(Installed(1, "One", client: "BepInEx/plugins/one.dll"));
        await app.SignedInAsync();

        // The file of the mod is missing.
        var status = await app.StatusAsync();
        Assert.Contains("files for players", Text(status, "lastError"));
        Assert.DoesNotContain(_temp, Text(status, "lastError"));
        Assert.Equal("running", Text(status, "state"));
        await app.StopHostAsync();

        ClientFile(app, 1, "BepInEx/plugins/one.dll");
        var next = await App().SignedInAsync();
        Assert.Null(Text(await next.StatusAsync(), "lastError"));
        Assert.True(File.Exists(Path.Combine(app.Paths.DataDir, "pack", "player-pack.zip")));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Pack_trouble_while_installing_Fika_does_not_keep_SPT_stopped(bool retry)
    {
        var app = App();
        app.Forge.WithFika();
        app.Forge.Down = retry;
        // The new pack cannot take this name.
        Directory.CreateDirectory(Path.Combine(app.Paths.Pack, "player-pack.zip", "in-the-way"));
        await app.SignedInAsync();
        if (retry)
        {
            Assert.Empty(app.Spt.Calls);
            app.Forge.Down = false;
            await app.PostAsync("fika/retry");
        }

        var status = await app.IdleAsync();
        Assert.Equal(("running", "3.0.0"), (Text(status, "state"), Text(status, "fikaVersion")));
        Assert.Contains("The files for players could not be updated", Text(status, "lastError"));
        Assert.EndsWith("Fika itself is installed, so SPT is started anyway.", Text(status, "lastError"));
    }

    [Theory]
    [InlineData("3.0")]
    [InlineData("v3.0.0")]
    public async Task Two_ways_to_write_one_Fika_version_are_the_same(string client)
    {
        var app = App();
        app.Store.Save([ManagerApp.Fika(FikaServer, "3.0.0"), ManagerApp.Fika(FikaClient, client)]);
        app.Forge.Updates[FikaServer] = ApiForge.Version(FikaServer, "3.1.0");
        app.Forge.Updates[FikaClient] = ApiForge.Version(FikaClient, client.Replace("3.0", "3.1"));
        await app.SignedInAsync();

        var status = await app.StatusAsync();
        Assert.Equal(("running", "3.0.0", null), (Text(status, "state"), Text(status, "fikaVersion"), Text(status, "lastError")));
        var fika = Items((await app.GetAsync("mods")).Json, "mods").Single();
        Assert.Equal(("3.1.0", null), (Text(fika, "update"), Text(fika, "note")));
    }

    [Fact]
    public async Task Start_clears_what_earlier_changes_left()
    {
        var app = App().WithFika(Installed(1, "One"));
        string Put(params string[] names)
        {
            var file = Path.Combine([app.Paths.DataDir, .. names]);
            Directory.CreateDirectory(Path.GetDirectoryName(file)!);
            File.WriteAllText(file, "x");
            return file;
        }
        string[] stay = [Put("downloads", "1-10"), Put("downloads", "my notes.txt"), Put("backups", "1-9"), Put("1-9.part")];
        string[] go = [Put("downloads", "1-9"), Put("downloads", "2-10"), Put("downloads", "1-10.part"), Put("downloads", "2-1.part"),
            Put("staging", "a", "server", "x.dll"), Put("staging", "b")];

        await app.SignedInAsync();

        Assert.All(stay, file => Assert.True(File.Exists(file), file));
        Assert.All(go, file => Assert.False(File.Exists(file), file));
        Assert.Empty(Directory.GetFileSystemEntries(Path.Combine(app.Paths.DataDir, "staging")));
        Assert.Equal("running", Text(await app.StatusAsync(), "state"));
    }

    [Fact]
    public async Task Clearing_follows_no_links()
    {
        var app = App().WithFika();
        var outside = Path.Combine(_temp, "outside");
        Directory.CreateDirectory(outside);
        File.WriteAllText(Path.Combine(outside, "1-9"), "x");
        ModFilesTests.LinkFolder(app.Paths.Downloads, outside);
        Directory.CreateDirectory(Path.Combine(app.Paths.DataDir, "staging"));
        ModFilesTests.LinkFolder(Path.Combine(app.Paths.DataDir, "staging", "a"), outside);

        await app.SignedInAsync();

        Assert.True(File.Exists(Path.Combine(outside, "1-9")));
        Assert.False(Directory.Exists(Path.Combine(app.Paths.DataDir, "staging", "a")));
        Assert.Equal("running", Text(await app.StatusAsync(), "state"));
    }

    [Fact]
    public async Task Trouble_with_clearing_does_not_stop_the_start()
    {
        var app = App().WithFika();
        Directory.CreateDirectory(app.Paths.Downloads);
        var (stuck, next) = (Path.Combine(app.Paths.Downloads, "1-1.part"), Path.Combine(app.Paths.Downloads, "2-2.part"));
        Directory.CreateDirectory(stuck); // Not a file at all.
        File.WriteAllText(next, "x");
        File.WriteAllText(Path.Combine(app.Paths.DataDir, "staging"), "a file");

        await app.SignedInAsync();

        Assert.False(File.Exists(next));
        var status = await app.StatusAsync();
        Assert.Equal(("running", null), (Text(status, "state"), Text(status, "lastError")));
    }

    // ---- Server buttons ----

    [Fact]
    public async Task Buttons_start_stop_and_restart()
    {
        var app = await App().WithFika().SignedInAsync();

        foreach (var button in new[] { "stop", "start", "restart" })
        {
            var answer = await app.PostAsync("server/" + button);
            Assert.Equal((HttpStatusCode.OK, "{}"), (answer.Code, answer.Json.ToString()));
        }

        Assert.Equal(["start", "stop", "start", "stop", "start"], app.Spt.Calls);
    }

    [Fact]
    public async Task Buttons_are_refused_while_a_change_runs()
    {
        var app = await App().WithFika(Installed(1, "One")).SignedInAsync();
        var hold = new Hold();
        app.Forge.Mod(2, "Two", "1.0.0", "compatible", "BepInEx/plugins/two.dll").OnDownload = hold.WaitAsync;
        var plan = await PlanIdAsync(app, "install", 2);
        var other = await PlanIdAsync(app, "remove", 1);

        var applied = await app.PostAsync("apply", new { planId = plan });
        Assert.Equal((HttpStatusCode.Accepted, "{}"), (applied.Code, applied.Json.ToString()));

        foreach (var button in new[] { "start", "stop", "restart" })
        {
            var refused = await app.PostAsync("server/" + button);
            Assert.Equal(HttpStatusCode.Conflict, refused.Code);
            Assert.NotEqual("", refused.Message);
        }
        Assert.Equal(HttpStatusCode.Conflict, (await app.PostAsync("apply", new { planId = other })).Code);
        Assert.Equal(HttpStatusCode.Conflict, (await app.PostAsync("plan", new { kind = "remove", modIds = new[] { 1 } })).Code);
        Assert.Equal(["start"], app.Spt.Calls);

        hold.Release();
        Assert.Null(Text(await app.IdleAsync(), "lastError"));
        // Applying a change drops the other plans.
        Assert.Equal(HttpStatusCode.NotFound, (await app.PostAsync("apply", new { planId = other })).Code);
    }

    [Fact]
    public async Task Change_is_refused_while_a_button_works_and_the_plan_stays()
    {
        var app = await App().WithFika(Installed(1, "One")).SignedInAsync();
        var plan = await PlanIdAsync(app, "remove", 1);
        var stopping = app.Spt.HoldStop();
        var stop = app.PostAsync("server/stop");
        await app.StatusWhenAsync(s => Text(s, "state") == "stopping");

        Assert.Equal(HttpStatusCode.Conflict, (await app.PostAsync("apply", new { planId = plan })).Code);
        Assert.Equal(HttpStatusCode.Conflict, (await app.PostAsync("server/start")).Code);
        stopping.SetResult();
        Assert.Equal(HttpStatusCode.OK, (await stop).Code);

        Assert.Equal(HttpStatusCode.Accepted, (await app.PostAsync("apply", new { planId = plan })).Code);
        await app.IdleAsync();
        Assert.DoesNotContain(app.Store.Load(), m => m.ModId == 1);
    }

    [Fact]
    public async Task Apply_and_a_button_at_the_same_moment_never_both_run()
    {
        var app = await App().WithFika(Installed(1, "One")).SignedInAsync();
        app.Forge.Mod(2, "Two", "1.0.0", "compatible", "BepInEx/plugins/two.dll");
        for (var round = 0; round < 25; round++)
        {
            var hold = new Hold();
            app.Forge.OnDownload = hold.WaitAsync;
            var stopping = app.Spt.HoldStop();
            var plan = await PlanIdAsync(app, "install", 2);
            using var together = new Barrier(2);

            var apply = Task.Run(() => { together.SignalAndWait(); return app.PostAsync("apply", new { planId = plan }); });
            var stop = Task.Run(() => { together.SignalAndWait(); return app.PostAsync("server/stop"); });
            // Whichever got in is held up, so the other must be refused before anything is let go.
            var changed = (await apply).Code == HttpStatusCode.Accepted;
            if (changed) Assert.Equal(HttpStatusCode.Conflict, (await stop.WaitAsync(TimeSpan.FromSeconds(20))).Code);
            else Assert.Equal(HttpStatusCode.Conflict, (await apply).Code);
            stopping.SetResult();
            hold.Release();
            if (!changed) Assert.Equal(HttpStatusCode.OK, (await stop).Code);
            Assert.Null(Text(await app.IdleAsync(), "lastError"));

            if (changed)
            {
                await app.PostAsync("apply", new { planId = await PlanIdAsync(app, "remove", 2) });
                await app.IdleAsync();
            }
        }
    }

    [Fact]
    public async Task Checking_and_beginning_are_one_step()
    {
        var gate = new OperationGate(App().WithFika().Services.GetRequiredService<IHostApplicationLifetime>(), new FakeTime());
        var release = new TaskCompletionSource();
        Exception? refusal = null;
        var second = new Thread(() => refusal = Record.Exception(() => { _ = gate.Begin(Operation.Button(), () => { }, _ => release.Task); }));

        var first = gate.Begin(Operation.Change(), () =>
        {
            // The other one comes while this one is still being checked. It must wait, and then be refused.
            second.Start();
            Assert.True(SpinWait.SpinUntil(
                () => second.ThreadState.HasFlag(ThreadState.WaitSleepJoin) || !second.IsAlive, TimeSpan.FromSeconds(20)));
            Assert.True(second.IsAlive, "The second operation did not wait.");
        }, _ => release.Task);

        second.Join();
        Assert.IsType<RefusedException>(refusal);
        release.SetResult();
        await first;
        Assert.Null(gate.Current);
    }

    // ---- Plans ----

    [Fact]
    public async Task Plan_is_shown_and_applied_once()
    {
        var app = await App().WithFika().SignedInAsync();
        app.Forge.Mod(2, "Two", "1.0.0", "unknown", "BepInEx/plugins/two.dll", "user/mods/two/two.dll");

        var plan = (await app.PostAsync("plan", new { kind = "install", modIds = new[] { 2 } })).Json;
        Assert.Equal(["id", "changes", "warnings", "repairs", "queueOnly", "queued"], Names(plan));
        var change = Assert.Single(Items(plan, "changes"));
        Assert.Equal(["kind", "name", "version", "adds", "neededBy"], Names(change));
        Assert.Equal(("install", "Two", "1.0.0"), (Text(change, "kind"), Text(change, "name"), Text(change, "version")));
        Assert.Contains("Fika", Assert.Single(Items(plan, "warnings")).GetString());

        // A second click at the same moment.
        var id = Text(plan, "id");
        var codes = (await Task.WhenAll(Enumerable.Range(0, 2).Select(_ => app.PostAsync("apply", new { planId = id })))).Select(a => a.Code).ToList();
        Assert.Single(codes, HttpStatusCode.Accepted);
        Assert.Null(Text(await app.IdleAsync(), "lastError"));
        Assert.Contains(app.Store.Load(), m => m.ModId == 2);
        Assert.Equal(HttpStatusCode.NotFound, (await app.PostAsync("apply", new { planId = id })).Code);

        var removal = (await app.PostAsync("plan", new { kind = "remove", modIds = new[] { 2 } })).Json;
        change = Assert.Single(Items(removal, "changes"));
        Assert.Equal(("remove", null), (Text(change, "kind"), Text(change, "version")));
    }

    [Fact]
    public async Task Plans_end_after_ten_minutes_and_twenty_are_kept()
    {
        var app = await App().WithFika(Installed(1, "One")).SignedInAsync();
        var old = await PlanIdAsync(app, "remove", 1);
        app.Time.Advance(TimeSpan.FromMinutes(10));
        Assert.Equal(HttpStatusCode.NotFound, (await app.PostAsync("apply", new { planId = old })).Code);

        var plans = new List<string>();
        for (var i = 0; i < 21; i++) plans.Add(await PlanIdAsync(app, "remove", 1));
        Assert.Equal(HttpStatusCode.NotFound, (await app.PostAsync("apply", new { planId = plans[0] })).Code);
        Assert.Equal(HttpStatusCode.Accepted, (await app.PostAsync("apply", new { planId = plans[1] })).Code);
        await app.IdleAsync();
        Assert.Equal(HttpStatusCode.NotFound, (await app.PostAsync("apply", new { planId = plans[20] })).Code);
    }

    [Fact]
    public async Task Plan_made_across_a_change_is_not_kept()
    {
        var app = await App().WithFika(Installed(1, "One")).SignedInAsync();
        var hold = new Hold();
        app.Forge.Mod(2, "Two", "1.0.0", "compatible", "BepInEx/plugins/two.dll").OnDependencies = hold.WaitAsync;
        var slow = app.PostAsync("plan", new { kind = "install", modIds = new[] { 2 } });
        await hold.Reached;

        await app.PostAsync("apply", new { planId = await PlanIdAsync(app, "remove", 1) });
        await app.IdleAsync();
        hold.Release();

        Assert.Equal(HttpStatusCode.Conflict, (await slow).Code);
    }

    [Fact]
    public async Task Refused_plans_say_why()
    {
        var app = await App().WithFika().SignedInAsync();

        var refused = await app.PostAsync("plan", new { kind = "remove", modIds = new[] { FikaServer } });
        Assert.Equal((HttpStatusCode.UnprocessableEntity, "Fika cannot be removed."), (refused.Code, refused.Message));

        app.Forge.Down = true;
        var down = await app.PostAsync("plan", new { kind = "install", modIds = new[] { 2 } });
        Assert.Equal((HttpStatusCode.ServiceUnavailable, "The Forge can't be reached."), (down.Code, down.Message));
    }

    [Fact]
    public async Task Failed_change_is_shown_without_server_paths()
    {
        var app = await App().WithFika(Installed(1, "One")).SignedInAsync();
        app.Forge.Mod(2, "Two", "1.0.0", "compatible", "BepInEx/plugins/two.dll");
        app.Forge.OnDownload = _ => throw new IOException($"Access to the path '{Path.Combine(app.Paths.Downloads, "2-1")}' is denied.");

        await app.PostAsync("apply", new { planId = await PlanIdAsync(app, "install", 2) });

        var error = Text(await app.IdleAsync(), "lastError")!;
        Assert.Contains("Downloading Two failed", error);
        Assert.Contains("No mods were changed.", error);
        Assert.DoesNotContain(_temp, error);
    }

    // ---- Shutdown ----

    [Fact]
    public async Task Shutdown_during_a_change_cancels_it_and_then_stops_SPT()
    {
        var app = await App().WithFika(Installed(1, "One")).SignedInAsync();
        var began = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var cancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var letGo = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        app.Forge.Mod(2, "Two", "1.0.0", "compatible", "BepInEx/plugins/two.dll").OnDownload = async ct =>
        {
            using var _ = ct.Register(() => cancelled.TrySetResult());
            began.TrySetResult();
            await letGo.Task;
            ct.ThrowIfCancellationRequested();
        };
        await app.PostAsync("apply", new { planId = await PlanIdAsync(app, "install", 2) });
        await began.Task;

        var stop = app.StopHostAsync();
        await cancelled.Task.WaitAsync(TimeSpan.FromSeconds(20));
        // The change has not ended yet, so SPT is not touched.
        Assert.Equal(["start"], app.Spt.Calls);
        Assert.False(stop.IsCompleted);
        letGo.SetResult();
        await stop.WaitAsync(TimeSpan.FromSeconds(20));

        Assert.Equal(["start", "stop"], app.Spt.Calls);
        Assert.Equal(3, app.Store.Load().Count);
    }

    [Fact]
    public async Task Shutdown_during_the_first_Fika_install_ends()
    {
        var app = App();
        var hold = new Hold();
        app.Forge.WithFika().OnDownload = hold.WaitAsync;
        await app.SignedInAsync(settled: false);
        await hold.Reached;

        await app.StopHostAsync().WaitAsync(TimeSpan.FromSeconds(20));

        Assert.Equal(["stop"], app.Spt.Calls);
    }

    [Fact]
    public async Task Slow_restart_does_not_start_SPT_again_at_shutdown()
    {
        var app = await App().WithFika().SignedInAsync();
        var stopping = app.Spt.HoldStop();
        var restart = app.PostAsync("server/restart");
        await app.StatusWhenAsync(s => Text(s, "state") == "stopping");

        var stop = app.StopHostAsync();
        // Nothing new may begin now.
        while ((await app.PostAsync("server/start")).Message != "The manager is closing.") await Task.Yield();
        stopping.SetResult();
        await stop.WaitAsync(TimeSpan.FromSeconds(20));
        await restart;

        Assert.Equal(["start", "stop", "stop"], app.Spt.Calls);
    }

    // ---- Installed mods ----

    [Fact]
    public async Task Mods_not_for_this_SPT_version_are_marked()
    {
        var app = App().WithFika(Installed(1, "Old", server: "old/old.dll"), Installed(2, "Good", "1.0.0", client: "BepInEx/plugins/g.dll"),
            Installed(3, "Held", server: "h/h.dll", client: "BepInEx/plugins/h.dll"));
        Directory.CreateDirectory(Path.Combine(app.Paths.UserMods, "hand"));
        app.Forge.Incompatible.Add(1);
        app.Forge.Updates[2] = ApiForge.Version(2, "1.1.0");
        app.Forge.Blocked[3] = "Old needs version ^1.0.0.";
        app.Forge.Updates[FikaServer] = ApiForge.Version(FikaServer, "3.1.0");
        app.Forge.Updates[FikaClient] = ApiForge.Version(FikaClient, "3.1.0");
        await app.SignedInAsync();

        var answer = (await app.GetAsync("mods")).Json;

        Assert.Equal(["mods", "byHand", "updatesError", "updatesChecked", "forgeNote"], Names(answer));
        var mods = Items(answer, "mods");
        Assert.All(mods, m => Assert.Equal(
            ["ids", "name", "version", "url", "server", "client", "builtIn", "update", "unsupported", "note", "uploaded", "untested", "lacks", "fix", "fromForge"], Names(m)));
        Assert.Equal(["Fika", "Good", "Held", "Old"], mods.Select(m => Text(m, "name")));
        Assert.Equal([FikaServer, FikaClient], Items(mods[0], "ids").Select(i => i.GetInt32()));
        Assert.Equal([true, false, false, false], mods.Select(m => m.GetProperty("builtIn").GetBoolean()));
        Assert.Equal(["3.1.0", "1.1.0", null, null], mods.Select(m => Text(m, "update")));
        Assert.Equal([false, false, false, true], mods.Select(m => m.GetProperty("unsupported").GetBoolean()));
        Assert.Contains("Old needs version ^1.0.0.", Text(mods[2], "note"));
        Assert.Equal([false, true, true, true], mods.Select(m => m.GetProperty("fromForge").GetBoolean()));
        Assert.Null(Text(mods[1], "note"));
        Assert.Equal([(false, true), (true, true), (true, false)],
            mods[1..].Select(m => (m.GetProperty("server").GetBoolean(), m.GetProperty("client").GetBoolean())));
        Assert.StartsWith("https://github.com/project-fika/", Text(mods[0], "url"));
        Assert.All(mods[1..], m => Assert.StartsWith("https://sp-mod.com/mod/", Text(m, "url")));
        Assert.Equal("hand", Assert.Single(Items(answer, "byHand")).GetString());
        Assert.Null(Text(answer, "updatesError"));
    }

    [Fact]
    public async Task Fika_update_needs_the_same_version_for_both_parts()
    {
        var app = App().WithFika();
        app.Forge.Updates[FikaServer] = ApiForge.Version(FikaServer, "3.1.0");
        await app.SignedInAsync();

        var fika = Items((await app.GetAsync("mods")).Json, "mods").Single();

        Assert.Null(Text(fika, "update"));
        Assert.NotNull(Text(fika, "note"));
    }

    [Fact]
    public async Task Forge_down_keeps_the_rest_working()
    {
        var app = App().WithFika(Installed(1, "One"));
        app.Forge.Away = true;
        await app.SignedInAsync();

        var search = await app.GetAsync("search?q=x");
        Assert.Equal((HttpStatusCode.ServiceUnavailable, "The Forge can't be reached. Use a GitHub link or upload the mod."), (search.Code, search.Message));
        Assert.Equal("running", Text(await app.StatusAsync(), "state"));
        var mods = (await app.GetAsync("mods")).Json;
        Assert.Equal(2, Items(mods, "mods").Length);
        Assert.Null(Text(mods, "updatesError"));
        foreach (var button in new[] { "stop", "start", "restart" })
            Assert.Equal(HttpStatusCode.OK, (await app.PostAsync("server/" + button)).Code);
    }

    private const string ForgeNote =
        "The Forge can't be reached, so mods from there get no updates. To update one, paste its GitHub link under \"Add a mod\".";

    private static async Task<(string? Error, string? Note, string? Fika, string? One)> NewsAsync(ManagerApp app)
    {
        var mods = (await app.GetAsync("mods")).Json;
        return (Text(mods, "updatesError"), Text(mods, "forgeNote"), Of("Fika"), Of("One"));

        string? Of(string name) => Items(mods, "mods").Where(m => Text(m, "name") == name).Select(m => Text(m, "update")).SingleOrDefault();
    }

    [Fact]
    public async Task A_Forge_that_is_away_is_a_note_and_asked_again_after_half_an_hour()
    {
        var app = App().WithFika(Installed(1, "One"));
        app.Forge.Away = true;
        await app.SignedInAsync();
        app.Forge.Updates[1] = ApiForge.Version(1, "1.1.0");

        Assert.Equal((null, ForgeNote, null, null), await NewsAsync(app));
        app.Forge.Away = false;
        app.Time.Advance(TimeSpan.FromMinutes(29));
        Assert.Equal(ForgeNote, (await NewsAsync(app)).Note);
        Assert.Equal(1, app.Forge.UpdateChecks);

        // It works again without a restart.
        app.Time.Advance(TimeSpan.FromMinutes(1));
        Assert.Equal((null, null, null, "1.1.0"), await NewsAsync(app));

        // An older answer is better than none.
        app.Time.Advance(TimeSpan.FromMinutes(30));
        app.Forge.Away = true;
        Assert.Equal((null, ForgeNote, null, "1.1.0"), await NewsAsync(app));
        Assert.Equal(3, app.Forge.UpdateChecks);

        app.Forge.Away = false;
        await app.PostAsync("updates/check");
        Assert.Equal((null, null, null, "1.1.0"), await NewsAsync(app));
        Assert.Equal(4, app.Forge.UpdateChecks);
    }

    [Fact]
    public async Task Without_mods_from_the_Forge_nobody_hears_that_it_is_away()
    {
        var app = App().WithFika();
        app.Forge.Away = true;
        await app.SignedInAsync();

        Assert.Equal((null, null, null, null), await NewsAsync(app));
        Assert.Equal(0, app.Forge.UpdateChecks);
    }

    [Fact]
    public async Task Fika_is_updated_while_the_Forge_is_away()
    {
        var app = App().WithFika(Installed(1, "One"));
        app.Forge.WithFika("3.1.0");
        foreach (var id in new[] { FikaServer, FikaClient }) app.Forge.Updates[id] = app.Forge.Mods[id].Version!;
        app.Forge.Updates[1] = ApiForge.Version(1, "2.0.0");
        app.Forge.Away = true;
        await app.SignedInAsync();

        Assert.Equal((null, ForgeNote, "3.1.0", null), await NewsAsync(app));
        // As with "Update all" on a page that still shows the other update.
        var plan = (await app.PostAsync("plan", new { kind = "update", modIds = new[] { FikaServer, FikaClient, 1 } })).Json;
        Assert.Equal(2, Items(plan, "changes").Length);
        Assert.Contains("One is not updated: The Forge can't be reached.", Items(plan, "warnings").Select(w => w.GetString()));
        await app.PostAsync("apply", new { planId = Text(plan, "id") });
        Assert.Null(Text(await app.IdleAsync(), "lastError"));
        Assert.Equal("3.1.0", app.Store.Load().Single(m => m.ModId == FikaServer).Version);
    }

    [Fact]
    public async Task Trouble_with_Fikas_updates_is_told_and_soon_asked_again()
    {
        var app = App().WithFika();
        app.Forge.Down = true; // So GitHub is, too.
        await app.SignedInAsync();

        Assert.StartsWith("Fika's updates could not be checked.", (await NewsAsync(app)).Error);
        app.Forge.Down = false;
        app.Time.Advance(TimeSpan.FromSeconds(59));
        Assert.NotNull((await NewsAsync(app)).Error);
        app.Time.Advance(TimeSpan.FromSeconds(1));
        Assert.Null((await NewsAsync(app)).Error);
    }

    [Fact]
    public async Task Updates_can_be_checked_at_once()
    {
        var app = await App().WithFika(Installed(1, "One")).SignedInAsync();
        await app.GetAsync("mods");
        app.Forge.Updates[1] = ApiForge.Version(1, "1.1.0");

        Assert.Equal(HttpStatusCode.OK, (await app.PostAsync("updates/check")).Code);

        var mods = Items((await app.GetAsync("mods")).Json, "mods");
        Assert.Contains(mods, m => Text(m, "update") == "1.1.0");
        Assert.Equal((2, 1), (app.Forge.UpdateChecks, app.Forge.Refreshes));
    }

    [Fact]
    public async Task The_page_is_told_when_updates_were_last_checked()
    {
        var app = await App().WithFika(Installed(1, "One")).SignedInAsync();
        async Task<DateTimeOffset?> CheckedAsync() =>
            Text((await app.GetAsync("mods")).Json, "updatesChecked") is { } time ? DateTimeOffset.Parse(time) : null;

        var first = app.Time.GetUtcNow();
        Assert.Equal(first, await CheckedAsync());

        app.Time.Advance(TimeSpan.FromMinutes(10));
        Assert.Equal(first, await CheckedAsync());

        await app.PostAsync("updates/check");
        Assert.Equal(first + TimeSpan.FromMinutes(10), await CheckedAsync());

        // A failed check is not a check.
        app.Time.Advance(TimeSpan.FromMinutes(10));
        app.Forge.Down = true;
        await app.PostAsync("updates/check");
        Assert.Equal(first + TimeSpan.FromMinutes(10), await CheckedAsync());
    }

    [Fact]
    public async Task Checking_at_once_waits_for_a_slow_Forge()
    {
        var app = await App().WithFika(Installed(1, "One")).SignedInAsync();
        await app.GetAsync("mods");
        var hold = new Hold();
        app.Forge.OnUpdates = hold.WaitAsync;
        app.Forge.Updates[1] = ApiForge.Version(1, "1.1.0");

        var asked = app.PostAsync("updates/check");
        await app.Time.TimerStarted(TimeSpan.FromSeconds(20));
        app.Time.Advance(TimeSpan.FromSeconds(10));
        await Task.Delay(100);
        Assert.False(asked.IsCompleted);
        hold.Release();

        Assert.Equal(HttpStatusCode.OK, (await asked).Code);
        Assert.Contains(Items((await app.GetAsync("mods")).Json, "mods"), m => Text(m, "update") == "1.1.0");
    }

    [Fact]
    public async Task Slow_Forge_does_not_hold_up_the_installed_list()
    {
        var app = App().WithFika(Installed(1, "One"));
        var hold = new Hold();
        app.Forge.OnUpdates = hold.WaitAsync;
        app.Forge.WithFika("3.1.0");
        foreach (var id in new[] { FikaServer, FikaClient }) app.Forge.Updates[id] = app.Forge.Mods[id].Version!;
        await app.SignedInAsync();

        var asked = app.GetAsync("mods");
        await app.Time.TimerStarted(TimeSpan.FromSeconds(3));
        await hold.Reached; // From then on its 20 seconds count.
        app.Time.Advance(TimeSpan.FromSeconds(3));
        var early = (await asked).Json;
        Assert.Equal(2, Items(early, "mods").Length);
        Assert.Contains("Still checking", Text(early, "updatesError"));
        Assert.Equal("3.1.0", Text(Items(early, "mods")[0], "update"));

        // Given up after 20 seconds in all.
        app.Time.Advance(TimeSpan.FromSeconds(17));
        var late = (await app.GetAsync("mods")).Json;
        Assert.Equal((null, ForgeNote), (Text(late, "updatesError"), Text(late, "forgeNote")));
        Assert.Equal(1, app.Forge.UpdateChecks);
    }

    [Fact]
    public async Task The_managers_own_mod_is_not_listed_as_added_by_hand()
    {
        var app = App().WithFika();
        foreach (var folder in new[] { "hand", "spt-server-manager" }) Directory.CreateDirectory(Path.Combine(app.Paths.UserMods, folder));
        await app.SignedInAsync();

        Assert.Equal("hand", Assert.Single(Items((await app.GetAsync("mods")).Json, "byHand")).GetString());
    }

    [Fact]
    public async Task SPT_left_from_before_has_to_be_stopped_first()
    {
        var app = App().WithFika();
        app.Spt.Leftover = true;
        await app.SignedInAsync();

        Assert.Contains("still running from before", (await app.StatusAsync()).GetProperty("lastError").GetString());
        Assert.Contains("Click Stop", (await app.PostAsync("server/start")).Message);
        Assert.Contains("Click Stop", (await app.PostAsync("plan", new { kind = "remove", modIds = new[] { FikaMods.Server } })).Message);
        Assert.Empty(app.Spt.Calls);

        await app.PostAsync("server/stop");
        app.Spt.Leftover = false;
        Assert.Equal(HttpStatusCode.OK, (await app.PostAsync("server/start")).Code);

        var status = await app.IdleAsync();
        Assert.Equal(["stop", "start"], app.Spt.Calls);
        Assert.Equal(JsonValueKind.Null, status.GetProperty("lastError").ValueKind);
    }

    [Fact]
    public async Task The_page_says_what_keeps_SPT_from_starting()
    {
        var app = App().WithFika();
        app.Spt.OnStart = spt => spt.StartError = "SPT could not be started: Port 6969 is in use by another program.";
        await app.SignedInAsync();

        Assert.Contains("Port 6969", (await app.StatusAsync()).GetProperty("lastError").GetString());
    }

    [Fact]
    public async Task Mod_that_arrives_during_the_update_check_is_not_called_added_by_hand()
    {
        var app = App().WithFika(Installed(1, "One"));
        Directory.CreateDirectory(Path.Combine(app.Paths.UserMods, "hand"));
        var hold = new Hold();
        app.Forge.OnUpdates = hold.WaitAsync;
        await app.SignedInAsync();

        var asked = app.GetAsync("mods");
        await hold.Reached;
        Directory.CreateDirectory(Path.Combine(app.Paths.UserMods, "just-installed"));
        hold.Release();

        Assert.Equal("hand", Assert.Single(Items((await asked).Json, "byHand")).GetString());
    }

    // ---- Search ----

    [Fact]
    public async Task Search_shows_what_the_page_needs()
    {
        var app = App().WithFika(Installed(1, "One"));
        app.Forge.WithFika()
            .Mod(1, "One", "1.0.0", "compatible", "BepInEx/plugins/one.dll")
            .Mod(2, "Two", "2.0.0", "incompatible", "Two/SPT_Runtime/user/mods/two/two.dll", "Two/BepInEx/plugins/two.dll")
            .Mod(3, "Three", "3.0.0", "maybe")
            .Mod(4, "Four", "4.0.0", "compatible");
        app.Forge.Mods[4] = app.Forge.Mods[4] with { Version = null };
        await app.SignedInAsync();

        var results = Items((await app.GetAsync("search?q=x")).Json, "results");

        Assert.All(results, r => Assert.Equal(
            ["id", "name", "teaser", "url", "version", "server", "client", "fika", "installed"], Names(r)));
        Assert.Equal([1, 2, 3, 4], results.Select(r => r.GetProperty("id").GetInt32()));
        Assert.Equal(["1.0.0", "2.0.0", "3.0.0", null], results.Select(r => Text(r, "version")));
        Assert.Equal(["compatible", "incompatible", "unknown", "unknown"], results.Select(r => Text(r, "fika")));
        Assert.Equal([true, false, false, false], results.Select(r => r.GetProperty("installed").GetBoolean()));
        Assert.Equal(["False True", "True True", " ", " "], results.Select(r => $"{r.GetProperty("server")} {r.GetProperty("client")}"));
        Assert.Equal(("One teaser", "https://example.test/mod/1"), (Text(results[0], "teaser"), Text(results[0], "url")));
    }

    [Fact]
    public async Task File_lists_are_read_four_at_a_time_and_kept_for_a_week()
    {
        var app = App().WithFika();
        for (var id = 1; id <= 12; id++) app.Forge.Mod(id, "Mod " + id, "1.0.0", "compatible", "BepInEx/plugins/m.dll");
        app.Forge.OnFiles = async _ => await Task.Yield();
        await app.SignedInAsync();

        await app.GetAsync("search?q=x");
        Assert.Equal(12, app.Forge.FileReads);
        Assert.InRange(app.Forge.MostFileReadsAtOnce, 1, 4);
        await app.GetAsync("search?q=y");
        Assert.Equal(12, app.Forge.FileReads);
        app.Time.Advance(TimeSpan.FromDays(7));
        await app.GetAsync("search?q=x");
        Assert.Equal(24, app.Forge.FileReads);
    }

    [Fact]
    public async Task Search_ends_after_twenty_seconds()
    {
        var app = await App().WithFika().SignedInAsync();
        app.Forge.Mod(1, "One", "1.0.0", "compatible", "BepInEx/plugins/one.dll");
        var files = new Hold();
        app.Forge.OnFiles = files.WaitAsync;
        var slowFiles = app.GetAsync("search?q=x");
        await files.Reached;
        app.Time.Advance(TimeSpan.FromSeconds(20));
        // Without the file list the result is still useful.
        var one = Assert.Single(Items((await slowFiles).Json, "results"));
        Assert.Equal(JsonValueKind.Null, one.GetProperty("server").ValueKind);
        Assert.Equal(JsonValueKind.Null, one.GetProperty("client").ValueKind);

        var search = new Hold();
        app.Forge.OnSearch = search.WaitAsync;
        var slow = app.GetAsync("search?q=x");
        await search.Reached;
        app.Time.Advance(TimeSpan.FromSeconds(20));
        var answer = await slow;
        Assert.Equal(HttpStatusCode.ServiceUnavailable, answer.Code);
        Assert.Contains("too long", answer.Message);
    }

    [Theory]
    [InlineData("search", 200)]
    [InlineData("search?q=%20", 200)]
    [InlineData("search?q=LONG", 400)]
    public async Task Odd_searches_do_not_reach_the_Forge(string path, int code)
    {
        var app = await App().WithFika().SignedInAsync();
        app.Forge.OnSearch = _ => throw new InvalidOperationException("asked");

        Assert.Equal(code, (int)(await app.GetAsync(path.Replace("LONG", new string('x', 201)))).Code);
    }

    // ---- Log and player pack ----

    [Fact]
    public async Task Log_has_the_lines()
    {
        var app = await App().WithFika().SignedInAsync();
        app.Spt.Log = ["one", "two"];

        var log = (await app.GetAsync("log")).Json;

        Assert.Equal(["lines"], Names(log));
        Assert.Equal(["one", "two"], Items(log, "lines").Select(l => l.GetString()));
    }

    [Fact]
    public async Task Pack_is_sent_to_whoever_has_the_code()
    {
        var app = App().WithFika(Installed(1, "One", client: "BepInEx/plugins/one.dll"));
        ClientFile(app, 1, "BepInEx/plugins/one.dll");
        await app.SignedInAsync();
        var code = Text(await app.StatusAsync(), "packCode");
        using var friend = app.CreateDefaultClient();

        Assert.Equal(HttpStatusCode.NotFound, (await friend.GetAsync("/pack/" + new string('A', 43))).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await friend.GetAsync("/pack/x")).StatusCode);
        var answer = await friend.GetAsync("/pack/" + code);
        Assert.Equal(HttpStatusCode.OK, answer.StatusCode);
        Assert.Equal("application/zip", answer.Content.Headers.ContentType?.MediaType);
        Assert.Equal("spt-player-pack.zip", answer.Content.Headers.ContentDisposition?.FileName);
        var bytes = await answer.Content.ReadAsByteArrayAsync();
        using (var zip = new ZipArchive(new MemoryStream(bytes)))
            Assert.NotNull(zip.GetEntry("BepInEx/plugins/one.dll"));

        var request = new HttpRequestMessage(HttpMethod.Get, "/pack/" + code) { Headers = { Range = new RangeHeaderValue(10, 19) } };
        var part = await friend.SendAsync(request);
        Assert.Equal(HttpStatusCode.PartialContent, part.StatusCode);
        Assert.Equal(bytes[10..20], await part.Content.ReadAsByteArrayAsync());
    }

    [Fact]
    public async Task Without_a_pack_the_link_is_not_found()
    {
        var app = await App().WithFika().SignedInAsync();
        var code = Text(await app.StatusAsync(), "packCode");

        Assert.Equal(HttpStatusCode.NotFound, (await app.SendAsync(new HttpRequestMessage(HttpMethod.Get, "/pack/" + code))).Code);
    }

    [Fact]
    public async Task Change_renews_the_pack()
    {
        var app = App();
        app.Forge.WithFika();
        await app.SignedInAsync();

        var status = await app.StatusAsync();
        Assert.Null(Text(status, "lastError"));
        using var zip = ZipFile.OpenRead(Path.Combine(app.Paths.DataDir, "pack", "player-pack.zip"));
        Assert.NotNull(zip.GetEntry("BepInEx/plugins/Fika/Fika.Core.dll"));
    }
}
