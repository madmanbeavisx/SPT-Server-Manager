using System.Diagnostics;
using Manager.Core;
using Manager.Core.Archives;
using Manager.Core.Mods;
using Manager.Core.Server;

namespace Manager.Tests;

public sealed partial class ModChangeTests
{
    private static readonly string[] OldServerMods = ["a/a.dll=a1", "a/config.json=mine", "hand/own.dll=hand"];

    private readonly FakeServer _server = new();
    private readonly SettableTime _time = new();
    private readonly PackSpy _pack = new();
    private HookedFiles _files = null!;
    private RiggedBackups _backups = null!;
    private ChangeRunner _runner = null!;

    private void SetUpApplying()
    {
        _backups = new RiggedBackups(_paths, _time);
        _files = new HookedFiles(new ModFiles(_paths, Archives, _store));
        _runner = NewRunner();
        Write(Path.Combine(_paths.Profiles, "p1.json"), "profile one");
        Write(Path.Combine(_paths.Profiles, "sub", "p2.json"), "profile two");
    }

    private static ModArchive Archives => new([new ZipArchiveReader()]);

    // What a new start of the manager would use.
    private ChangeRunner NewRunner() =>
        new(_paths, _forge, Archives, _files, _store, _server, _backups, _pack);

    private static void Write(string file, string content)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        File.WriteAllText(file, content);
    }

    private static string[] Tree(string root) => !Directory.Exists(root) ? [] :
        Directory.GetFiles(root, "*", SearchOption.AllDirectories)
            .Select(f => $"{Path.GetRelativePath(root, f).Replace('\\', '/')}={File.ReadAllText(f)}")
            .Order(StringComparer.Ordinal).ToArray();

    private string[] ServerMods() => Tree(_paths.UserMods);
    private string[] ClientMods() => Tree(Path.Combine(_paths.DataDir, "client"));
    private string ChangeJson => Path.Combine(_paths.DataDir, "change.json");
    private string[] Backups() => !Directory.Exists(_paths.Backups) ? [] :
        Directory.GetFileSystemEntries(_paths.Backups).Select(f => Path.GetFileName(f)).Order(StringComparer.Ordinal).ToArray();

    private void AssertProfilesUntouched() =>
        Assert.Equal(["p1.json=profile one", "sub/p2.json=profile two"], Tree(_paths.Profiles));

    private static ModChange Change(ChangeKind kind, int id, string? version = null, params int[] dependsOn) =>
        new(kind, id, "guid." + id, "Mod " + id, version is null ? null : FakeForge.Version(id, version), dependsOn);

    private static ChangePlan Plan(params ModChange[] changes) => new(Guid.NewGuid(), changes, []);

    /// <summary>Mod 1 with server and client files and an edited setting, client-only mod 2, and a folder added by hand.</summary>
    private async Task<byte[]> InstallOldMods()
    {
        _forge.Archives[(1, "1.0.0")] = [("user/mods/a/a.dll", "a1"), ("user/mods/a/config.json", "shipped"), ("BepInEx/plugins/a.dll", "ca1")];
        _forge.Archives[(2, "1.0.0")] = [("BepInEx/plugins/c.dll", "c1")];
        _forge.Archives[(1, "2.0.0")] = [("user/mods/a/a.dll", "a2"), ("user/mods/a/new.dll", "n2"), ("BepInEx/plugins/a.dll", "ca2")];
        _forge.Archives[(2, "2.0.0")] = [("BepInEx/plugins/c.dll", "c2")];
        _forge.Archives[(3, "1.0.0")] = [("user/mods/s/s.dll", "s1")];
        _forge.Archives[(4, "1.0.0")] = [("BepInEx/plugins/d.dll", "d1")];
        await _runner.ApplyAsync(Plan(Change(ChangeKind.Install, 1, "1.0.0"), Change(ChangeKind.Install, 2, "1.0.0")), _ct);
        Write(Path.Combine(_paths.UserMods, "a", "config.json"), "mine");
        Write(Path.Combine(_paths.UserMods, "hand", "own.dll"), "hand");
        Directory.Delete(_paths.Backups, true);
        _files.Calls.Clear();
        _server.Calls.Clear();
        _server.State = ServerState.Running;
        _pack.Calls.Clear();
        _forge.Fetched.Clear();
        _time.Now += TimeSpan.FromMinutes(1);
        return File.ReadAllBytes(_paths.ModsJson);
    }

    private static ChangePlan ServerPlan() => Plan(Change(ChangeKind.Install, 3, "1.0.0"), Change(ChangeKind.Update, 1, "2.0.0", 3));

    private void AssertOldModsAreBack(byte[] modsJson)
    {
        Assert.Equal(OldServerMods, ServerMods());
        Assert.Equal(["1/BepInEx/plugins/a.dll=ca1", "2/BepInEx/plugins/c.dll=c1"], ClientMods());
        Assert.Equal(modsJson, File.ReadAllBytes(_paths.ModsJson));
        AssertProfilesUntouched();
    }

    private async Task<string> Failure(ChangePlan plan, CancellationToken ct = default)
    {
        var error = await Assert.ThrowsAnyAsync<Exception>(() => _runner.ApplyAsync(plan, ct));
        if (error is not OperationCanceledException) Assert.Equal(error.Message, _runner.LastError);
        Assert.False(_runner.Busy);
        Assert.Null(_runner.Step);
        Assert.NotNull(_runner.LastError);
        return _runner.LastError;
    }

    // ---- Order and scope ----

    [Fact]
    public async Task Server_change_backs_up_stops_swaps_starts()
    {
        var modsJson = await InstallOldMods();
        _server.OnStop = () => { Assert.Empty(Backups()); Assert.Equal(OldServerMods, ServerMods()); };
        _files.Before = name =>
        {
            Assert.Equal(["stop"], _server.Calls);
            Assert.Equal(["20260101-000100"], Backups());
            Assert.True(File.Exists(ChangeJson));
        };
        _server.OnStart = () => Assert.Contains("a/a.dll=a2", ServerMods());
        _server.OnWait = () => Assert.True(File.Exists(ChangeJson));

        await _runner.ApplyAsync(ServerPlan(), _ct);

        Assert.Equal(["stop", "start", "wait 00:03:00"], _server.Calls);
        Assert.Equal(["install 3", "install 1"], _files.Calls);
        Assert.Equal(["a/a.dll=a2", "a/config.json=mine", "a/new.dll=n2", "hand/own.dll=hand", "s/s.dll=s1"], ServerMods());
        var mods = _store.Load();
        Assert.Equal([1, 2, 3], mods.Select(m => m.ModId).Order());
        var updated = mods.Single(m => m.ModId == 1);
        Assert.Equal(("2.0.0", "guid.1", false), (updated.Version, updated.Guid, updated.BuiltIn));
        Assert.Equal([3], updated.DependsOn);
        Assert.Equal((null, false, null), (_runner.LastError, _runner.Busy, _runner.Step));
        Assert.False(File.Exists(ChangeJson));
        Assert.Equal(["1,2,3"], _pack.Calls);

        var backup = Path.Combine(_paths.Backups, "20260101-000100");
        Assert.Equal(OldServerMods, Tree(Path.Combine(backup, "mods")));
        Assert.Equal(["p1.json=profile one", "sub/p2.json=profile two"], Tree(Path.Combine(backup, "profiles")));
        Assert.Equal(2, Tree(Path.Combine(backup, "client")).Length);
        Assert.Equal(modsJson, File.ReadAllBytes(Path.Combine(backup, "mods.json")));
        AssertProfilesUntouched();
    }

    [Fact]
    public async Task Downloads_and_checks_finish_before_SPT_stops()
    {
        var modsJson = await InstallOldMods();
        _forge.Archives[(1, "2.0.0")] = null;
        var steps = new List<string?>();
        _forge.OnDownload = _ => steps.Add(_runner.Step);

        Assert.Equal("Mod 1: This file is not a zip or 7z file. No mods were changed. SPT is running.", await Failure(ServerPlan()));

        Assert.Equal(["Downloading Mod 3", "Downloading Mod 1"], steps);
        Assert.Empty(_server.Calls);
        Assert.Empty(Backups());
        AssertOldModsAreBack(modsJson);

        // The refused file is fetched again, the good one is not.
        _forge.Archives[(1, "2.0.0")] = [("user/mods/a/a.dll", "a2")];
        await _runner.ApplyAsync(ServerPlan(), _ct);
        Assert.Equal(["3 1.0.0", "1 2.0.0", "1 2.0.0"], _forge.Fetched);
        Assert.Null(_runner.LastError);
    }

    [Fact]
    public async Task Client_only_change_leaves_SPT_running()
    {
        await InstallOldMods();
        _files.Before = _ => Assert.True(File.Exists(ChangeJson));

        await _runner.ApplyAsync(Plan(Change(ChangeKind.Update, 2, "2.0.0"), Change(ChangeKind.Install, 4, "1.0.0")), _ct);
        await _runner.ApplyAsync(Plan(Change(ChangeKind.Remove, 4)), _ct);

        Assert.Empty(_server.Calls);
        Assert.Empty(Backups());
        Assert.Equal(["1/BepInEx/plugins/a.dll=ca1", "2/BepInEx/plugins/c.dll=c2"], ClientMods());
        Assert.Equal(["1,2,4", "1,2"], _pack.Calls);
        Assert.Equal(["client", "downloads", "mods.json", "staging"], DataEntries());
    }

    [Fact]
    public async Task Update_that_drops_the_server_part_is_not_client_only()
    {
        await InstallOldMods();
        _forge.Archives[(1, "2.0.0")] = [("BepInEx/plugins/a.dll", "ca2")];

        await _runner.ApplyAsync(Plan(Change(ChangeKind.Update, 1, "2.0.0")), _ct);

        Assert.Equal("stop", _server.Calls[0]);
        Assert.Single(Backups());
    }

    [Theory]
    [InlineData(ServerState.Stopped)]
    [InlineData(ServerState.Failed)]
    public async Task Stopped_server_stays_stopped(ServerState before)
    {
        await InstallOldMods();
        _server.State = before;
        _server.Healthy.Enqueue(false);

        await _runner.ApplyAsync(ServerPlan(), _ct);

        Assert.DoesNotContain("start", _server.Calls);
        Assert.Contains("s/s.dll=s1", ServerMods());
        Assert.Single(Backups());
    }

    [Fact]
    public async Task Starting_server_is_started_again()
    {
        await InstallOldMods();
        _server.State = ServerState.Starting;

        await _runner.ApplyAsync(Plan(Change(ChangeKind.Remove, 1)), _ct);

        Assert.Equal(["stop", "start", "wait 00:03:00"], _server.Calls);
        Assert.Equal(["hand/own.dll=hand"], ServerMods());
    }

    [Fact]
    public async Task First_install_of_Fika_is_built_in()
    {
        _forge.Archives[(FikaServer, "3.0.0")] = [("user/mods/fika/f.dll", "f")];
        _forge.Archives[(FikaClient, "3.0.0")] = [("BepInEx/plugins/Fika/Fika.Core.dll", "f")];

        await _runner.ApplyAsync(Plan(Change(ChangeKind.Install, FikaServer, "3.0.0"), Change(ChangeKind.Install, FikaClient, "3.0.0")), _ct);

        Assert.All(_store.Load(), m => Assert.True(m.BuiltIn));
        Assert.Equal(["stop"], _server.Calls);
    }

    [Fact]
    public async Task Failed_first_install_leaves_no_mods()
    {
        _forge.Archives[(FikaServer, "3.0.0")] = [("user/mods/fika/f.dll", "f")];
        _files.After = _ => throw new IOException("No space left on device.");

        Assert.Equal("Installing Mod 2357 failed: No space left on device. The previous mods are back. SPT is stopped.",
            await Failure(Plan(Change(ChangeKind.Install, FikaServer, "3.0.0"))));

        Assert.Empty(ServerMods());
        Assert.Empty(_store.Load());
        Assert.False(File.Exists(ChangeJson));
    }

    // ---- Failures ----

    [Fact]
    public async Task Mods_that_SPT_rejects_are_undone_although_SPT_runs()
    {
        var modsJson = await InstallOldMods();
        _server.OnStart = () => _server.ModsRejected = _server.Calls.Count(c => c == "start") == 1;

        var message = await Failure(ServerPlan());

        Assert.Equal("SPT does not accept the changed mods, and would run without any mod. The log says why. "
            + "The previous mods are back. SPT is running again.", message);
        AssertOldModsAreBack(modsJson);
    }

    [Fact]
    public async Task The_reason_SPT_gave_is_in_the_message_after_the_undo()
    {
        await InstallOldMods();
        _server.OnStart = () =>
        {
            var first = _server.Calls.Count(c => c == "start") == 1;
            _server.ModsRejected = first;
            _server.RejectionReason = first ? "Mod: A-B requires: Fika to be installed." : null;
        };

        Assert.Equal("SPT does not accept the changed mods, and would run without any mod. "
            + "SPT says: Mod: A-B requires: Fika to be installed. The previous mods are back. SPT is running again.",
            await Failure(ServerPlan()));
    }

    [Fact]
    public async Task A_change_is_kept_if_SPT_rejected_the_mods_before_it_too()
    {
        await InstallOldMods();
        _server.ModsRejected = true;

        await _runner.ApplyAsync(ServerPlan(), _ct);

        Assert.Null(_runner.LastError);
        Assert.Single(_server.Calls, "start");
    }

    [Fact]
    public async Task Unhealthy_start_restores_previous_mods()
    {
        var modsJson = await InstallOldMods();
        _server.Healthy.Enqueue(false);
        _server.OnStart = () =>
        {
            // The bad mods wrote something of their own.
            if (_server.Calls.Count(c => c == "start") == 1) Write(Path.Combine(_paths.UserMods, "s", "junk", "x.txt"), "x");
            else AssertOldModsAreBack(modsJson);
        };

        var message = await Failure(ServerPlan());

        Assert.Equal("SPT did not start with the changed mods. The previous mods are back. SPT is running again.", message);
        Assert.Equal(["stop", "start", "wait 00:03:00", "stop", "start", "wait 00:03:00"], _server.Calls);
        AssertOldModsAreBack(modsJson);
        Assert.False(File.Exists(ChangeJson));
        Assert.Equal(["1,2"], _pack.Calls);
        Assert.Single(Backups());

        await _runner.ApplyAsync(Plan(Change(ChangeKind.Install, 4, "1.0.0")), _ct);
        Assert.Null(_runner.LastError);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Previous_mods_that_do_not_start_either_are_reported(bool crashes)
    {
        var modsJson = await InstallOldMods();
        _server.Healthy.Enqueue(false);
        _server.Healthy.Enqueue(false);

        _server.StateWhenUnhealthy = crashes ? ServerState.Failed : ServerState.Starting;

        Assert.Equal("SPT did not start with the changed mods. The previous mods are back. "
            + (crashes ? "SPT is not running. See the log." : "SPT was started, but it does not answer. See the log."), await Failure(ServerPlan()));

        AssertOldModsAreBack(modsJson);
        Assert.False(File.Exists(ChangeJson));
    }

    [Fact]
    public async Task Clash_found_while_installing_is_undone()
    {
        var modsJson = await InstallOldMods();
        _forge.Archives[(5, "1.0.0")] = [("user/mods/a/a.dll", "clash")];

        var message = await Failure(Plan(Change(ChangeKind.Install, 3, "1.0.0"), Change(ChangeKind.Install, 5, "1.0.0")));

        Assert.Equal("Installing Mod 5 failed: Mod 1 already has the file a/a.dll. The previous mods are back. SPT is running again.", message);
        AssertOldModsAreBack(modsJson);
        Assert.Equal(["stop", "stop", "start", "wait 00:03:00"], _server.Calls);
        Assert.Empty(Directory.GetFiles(_paths.Downloads, "5-*")); // Damage can also show up only now.
    }

    [Fact]
    public async Task Failed_client_only_change_is_undone_without_touching_SPT()
    {
        var modsJson = await InstallOldMods();
        _files.After = name => { if (name == "install 4") throw new IOException("Disk trouble"); };

        var message = await Failure(Plan(Change(ChangeKind.Update, 2, "2.0.0"), Change(ChangeKind.Install, 4, "1.0.0")));

        Assert.Equal("Installing Mod 4 failed: Disk trouble. The previous mods are back. SPT is running.", message);
        AssertOldModsAreBack(modsJson);
        Assert.Empty(_server.Calls);
        Assert.Empty(Backups());
        Assert.Equal(["client", "downloads", "mods.json", "staging"], DataEntries());
        Assert.Equal(["1,2"], _pack.Calls);
    }

    [Fact]
    public async Task Server_that_does_not_stop_changes_nothing()
    {
        var modsJson = await InstallOldMods();
        _server.StateAfterStop = ServerState.Failed;

        Assert.Equal("SPT did not stop. No mods were changed. SPT may still be running.", await Failure(ServerPlan()));

        Assert.Equal(["stop"], _server.Calls);
        Assert.Empty(Backups());
        AssertOldModsAreBack(modsJson);
    }

    [Theory]
    [InlineData(ServerState.Running, true, "SPT is running again.")]
    [InlineData(ServerState.Running, false, "SPT is not running. See the log.")]
    [InlineData(ServerState.Stopped, true, "SPT is stopped.")]
    public async Task Failed_backup_changes_no_mods(ServerState before, bool startsAgain, string ending)
    {
        var modsJson = await InstallOldMods();
        _server.State = before;
        _server.Healthy.Enqueue(startsAgain);
        _server.StateWhenUnhealthy = ServerState.Failed;
        var file = Path.Combine(_paths.UserMods, "hand", "own.dll");
        string message;
        using (new FileStream(file, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            message = await Failure(ServerPlan());

        Assert.StartsWith("The backup could not be made: ", message); // The rest of it is the system's own text.
        Assert.EndsWith($". No mods were changed. {ending}", message);
        Assert.Equal(before == ServerState.Running ? ["stop", "start", "wait 00:03:00"] : ["stop"], _server.Calls);
        Assert.Empty(_files.Calls);
        Assert.Empty(Backups());
        Assert.False(File.Exists(ChangeJson));
        AssertOldModsAreBack(modsJson);
    }

    [Fact]
    public async Task Backup_without_the_rights_says_what_repairs_them()
    {
        await InstallOldMods();
        // The clock is asked during the backup. Real rights would not stop a test that runs as root.
        _time.Error = new UnauthorizedAccessException("Access to the path 'x' is denied.");

        Assert.Equal("The backup could not be made: Access to the path 'x' is denied. With Docker, restarting the container repairs the rights. "
            + "No mods were changed. SPT is running again.", await Failure(ServerPlan()));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Trouble_after_installing_Fika_starts_SPT_only_if_nothing_is_left_to_undo(bool undoLeft)
    {
        _forge.Mod(FikaServer, "Fika Server", "3.0.0").Mod(FikaClient, "Fika Client", "3.0.0");
        _forge.Archives[(FikaServer, "3.0.0")] = [("user/mods/fika/f.dll", "s")];
        _forge.Archives[(FikaClient, "3.0.0")] = [("BepInEx/plugins/f.dll", "c")];
        if (undoLeft)
            _files.After = name =>
            {
                if (name != $"install {FikaClient}") return;
                File.Delete(ChangeJson);
                Directory.CreateDirectory(ChangeJson); // Cannot be deleted as a file.
            };
        else _pack.Error = new IOException("no pack");
        var settings = new Manager.Web.ManagerSettings
        {
            Password = new Manager.Web.PlainPassword("x"), SptDir = _paths.SptDir, DataDir = _paths.DataDir, PristineConfigs = _temp, SptVersion = Spt, TestedSpt = "5.0.0", TestedFika = "3.0.0",
        };
        var fika = new Manager.Web.FikaSetup(_store, _planner, _runner, _server, settings);

        await Assert.ThrowsAsync<ChangeFailedException>(() => fika.InstallAndStartAsync(_ct));

        Assert.Equal("3.0.0", fika.InstalledVersion());
        Assert.Equal(undoLeft, _runner.UndoUnfinished);
        Assert.Equal(undoLeft ? ["stop"] : ["stop", "start"], _server.Calls);
    }

    [Fact]
    public async Task Failed_undo_keeps_everything_and_leaves_SPT_stopped()
    {
        await InstallOldMods();
        _server.Healthy.Enqueue(false);
        var backup = Path.Combine(_paths.Backups, "20260101-000100");
        var aside = Path.Combine(_temp, "aside");
        _server.OnStart = () => Directory.Move(Path.Combine(backup, "mods"), aside);

        var message = await Failure(ServerPlan());

        Assert.Equal("SPT did not start with the changed mods. The previous mods could not be put back: The backup is not complete. "
            + $"The backup is in {backup}. Restart the manager to try again. SPT is stopped.", message);
        Assert.True(_runner.UndoUnfinished);
        Assert.Equal(["stop", "start", "wait 00:03:00", "stop"], _server.Calls);
        Assert.True(File.Exists(ChangeJson));
        Assert.Contains("a/a.dll=a2", ServerMods()); // Nothing was deleted.
        AssertProfilesUntouched();

        // The same again at the next start, and no other change may take the place of the unfinished one.
        var next = NewRunner();
        var error = Assert.Throws<ChangeFailedException>(next.RecoverInterrupted);
        Assert.Equal("A mod change was interrupted. The previous mods could not be put back: The backup is not complete. "
            + $"The backup is in {backup}. Restart the manager to try again. SPT is stopped.", error.Message);
        Assert.True(next.UndoUnfinished);
        Assert.Equal(error.Message, next.LastError);
        Assert.True(File.Exists(ChangeJson));
        Assert.Contains("a/a.dll=a2", ServerMods());
        var refused = await Assert.ThrowsAsync<ChangeFailedException>(() => next.ApplyAsync(Plan(Change(ChangeKind.Remove, 2)), _ct));
        Assert.Equal($"The last change is not undone yet. The backup is in {backup}. Restart the manager to try again. "
            + "No mods were changed. SPT is stopped.", refused.Message);

        // With the backup in order it works after all.
        Directory.Move(aside, Path.Combine(backup, "mods"));
        NewRunner().RecoverInterrupted();
        Assert.Equal(OldServerMods, ServerMods());
        AssertProfilesUntouched();
    }

    [Fact]
    public async Task Undo_does_not_touch_files_while_SPT_cannot_be_stopped()
    {
        await InstallOldMods();
        _server.Healthy.Enqueue(false);
        _server.OnStart = () => _server.StateAfterStop = ServerState.Failed;

        var message = await Failure(ServerPlan());

        Assert.Equal("SPT did not start with the changed mods. The previous mods could not be put back: SPT did not stop. "
            + $"The backup is in {Path.Combine(_paths.Backups, "20260101-000100")}. Restart the manager to try again. SPT may still be running.", message);
        Assert.Contains("a/a.dll=a2", ServerMods());
        Assert.True(File.Exists(ChangeJson));
        AssertProfilesUntouched();
    }

    [Fact]
    public async Task Pack_trouble_does_not_undo_a_good_change()
    {
        await InstallOldMods();
        _pack.Error = new IOException("Disk trouble.");

        Assert.Equal("The files for players could not be updated: Disk trouble. The mods were changed. SPT is running again.", await Failure(ServerPlan()));

        Assert.Contains("s/s.dll=s1", ServerMods());
        Assert.False(File.Exists(ChangeJson));
        Assert.Equal(ServerState.Running, _server.State);
    }

    // ---- Interruption ----

    [Fact]
    public async Task Interrupted_change_is_undone_at_startup()
    {
        var modsJson = await InstallOldMods();
        // Killed between two mods: the first is installed and saved, the second is not.
        await KillDuring(() => _files.Before = name => { if (name == "install 1") Freeze(); }, ServerPlan());
        Assert.Contains("s/s.dll=s1", ServerMods());
        Assert.Equal(3, _store.Load().Count);

        Recover(modsJson);
        Assert.Single(Backups());
    }

    [Fact]
    public async Task Kill_right_before_the_swap_is_undone()
    {
        var modsJson = await InstallOldMods();
        await KillDuring(() => _files.Before = name => { if (name == "install 3") Freeze(); }, ServerPlan());

        Recover(modsJson);
    }

    [Fact]
    public async Task Kill_while_SPT_starts_is_undone()
    {
        var modsJson = await InstallOldMods();
        await KillDuring(() => _server.OnWait = Freeze, ServerPlan());
        Assert.Contains("a/a.dll=a2", ServerMods());

        Recover(modsJson);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Kill_during_the_undo_is_finished_at_the_next_start(bool old)
    {
        var modsJson = await InstallOldMods();
        _server.Healthy.Enqueue(false);
        await KillDuring(() => _server.OnStop = () => { if (_server.Calls.Count > 1) Freeze(); }, ServerPlan());

        // The undo got this far: copies half made, and an older undo left something behind.
        Write($"{_paths.UserMods}.restore-{Guid.NewGuid():N}/hand/own.dll", "ha");
        Write($"{_paths.DataDir}/client.restore-{Guid.NewGuid():N}/1/x", "half");
        if (old) Write($"{_paths.UserMods}.old-{Guid.NewGuid():N}/z/z.dll", "z");

        Recover(modsJson);
        Assert.Equal(["mods", "profiles"], Directory.GetDirectories(Path.Combine(_paths.SptDir, "user")).Select(f => Path.GetFileName(f)).Order());
    }

    [Fact]
    public async Task Interrupted_client_only_change_is_undone_at_startup()
    {
        var modsJson = await InstallOldMods();
        await KillDuring(() => _files.After = name => { if (name == "install 2") Freeze(); }, Plan(Change(ChangeKind.Update, 2, "2.0.0")));
        Assert.Contains("2/BepInEx/plugins/c.dll=c2", ClientMods());

        Recover(modsJson);
        Assert.Empty(Backups());
        Assert.DoesNotContain("client-undo", DataEntries());
    }

    [Fact]
    public async Task Kill_during_the_backup_needs_no_undo_and_is_not_taken_for_a_backup()
    {
        var modsJson = await InstallOldMods();
        Write(Path.Combine(_paths.Backups, "incomplete", "mods", "half.txt"), "half");

        NewRunner().RecoverInterrupted();
        AssertOldModsAreBack(modsJson);
        Assert.Empty(_pack.Calls);

        await _runner.ApplyAsync(ServerPlan(), _ct);
        Assert.Equal(["20260101-000100"], Backups());
        Assert.Equal(OldServerMods, Tree(Path.Combine(_paths.Backups, "20260101-000100", "mods")));
    }

    [Theory]
    [InlineData("not json")]
    [InlineData("null")]
    [InlineData("{}")]
    [InlineData("{\"Backup\":\"nowhere\",\"ClientOnly\":false}")]
    public async Task Recovery_that_cannot_work_deletes_nothing(string json)
    {
        var modsJson = await InstallOldMods();
        Write(ChangeJson, json);

        Assert.Throws<ChangeFailedException>(NewRunner().RecoverInterrupted);

        Assert.Equal(json, File.ReadAllText(ChangeJson));
        AssertOldModsAreBack(modsJson);
    }

    // ---- Cancellation ----

    [Theory]
    [InlineData("download")]
    [InlineData("stop")]
    public async Task Cancelling_before_the_backup_is_complete_changes_nothing(string at)
    {
        var modsJson = await InstallOldMods();
        using var closing = new CancellationTokenSource();
        if (at == "download") _forge.OnDownload = _ => closing.Cancel();
        else _server.OnStop = closing.Cancel;

        Assert.Equal("The change was cancelled. No mods were changed. " + (at == "download" ? "SPT is running." : "SPT is stopped."), await Failure(ServerPlan(), closing.Token));

        Assert.DoesNotContain("start", _server.Calls);
        Assert.False(File.Exists(ChangeJson));
        Assert.Empty(Backups());
        AssertOldModsAreBack(modsJson);
    }

    [Theory]
    [InlineData("between")]
    [InlineData("healthy")]
    public async Task Cancelling_after_the_first_file_leaves_the_undo_to_the_next_start(string at)
    {
        var modsJson = await InstallOldMods();
        using var closing = new CancellationTokenSource();
        if (at == "between") _files.After = _ => closing.Cancel();
        else _server.OnWait = closing.Cancel;

        Assert.Equal("The manager closed during the change. The next start undoes it. "
            + (at == "between" ? "SPT is stopped." : "SPT is starting."), await Failure(ServerPlan(), closing.Token));

        Assert.Equal(at == "between" ? 0 : 1, _server.Calls.Count(c => c == "start"));
        Assert.Equal(at == "between" ? 1 : 2, _files.Calls.Count);
        Assert.True(File.Exists(ChangeJson));
        AssertProfilesUntouched();
        Recover(modsJson);
    }

    [Fact]
    public async Task Cancelling_during_the_undo_finishes_it_without_a_start()
    {
        var modsJson = await InstallOldMods();
        using var closing = new CancellationTokenSource();
        _server.Healthy.Enqueue(false);
        _server.OnStop = () => { if (_server.Calls.Count > 1) closing.Cancel(); };

        Assert.Equal("SPT did not start with the changed mods. The previous mods are back. SPT is stopped.", await Failure(ServerPlan(), closing.Token));

        Assert.Equal(1, _server.Calls.Count(c => c == "start"));
        Assert.False(File.Exists(ChangeJson));
        AssertOldModsAreBack(modsJson);
    }

    // ---- One at a time, backups ----

    [Fact]
    public async Task Only_one_change_at_a_time()
    {
        await InstallOldMods();
        var reached = new TaskCompletionSource();
        var go = new ManualResetEventSlim();
        _files.Before = _ =>
        {
            reached.TrySetResult();
            Assert.True(go.Wait(TimeSpan.FromSeconds(10)));
        };
        var first = _runner.ApplyAsync(Plan(Change(ChangeKind.Install, 3, "1.0.0")), _ct);
        await reached.Task.WaitAsync(TimeSpan.FromSeconds(10));

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => _runner.ApplyAsync(ServerPlan(), _ct));
        Assert.Equal("Another change is running.", error.Message);
        Assert.Throws<InvalidOperationException>(_runner.RecoverInterrupted);
        Assert.Equal((true, "Installing Mod 3", null), (_runner.Busy, _runner.Step, _runner.LastError));

        go.Set();
        await first;
        Assert.False(_runner.Busy);
    }

    [Fact]
    public async Task Ten_backups_are_kept()
    {
        await InstallOldMods();
        string[] notBackups = ["my-copy", "20250101-000000-old", "2025010-000000"];
        foreach (var name in notBackups) Write(Path.Combine(_paths.Backups, name, "x"), "x");
        // The clock was wrong once, so these look newer than the one in use.
        for (var day = 1; day <= 10; day++) Write(Path.Combine(_paths.Backups, $"209901{day:00}-000000", "x"), "x");

        await _runner.ApplyAsync(ServerPlan(), _ct);

        var expected = Enumerable.Range(2, 9).Select(day => $"209901{day:00}-000000").Append("20260101-000100").Concat(notBackups);
        Assert.Equal(expected.Order(StringComparer.Ordinal), Backups());

        // Two changes in one second do not share a backup.
        await _runner.ApplyAsync(Plan(Change(ChangeKind.Remove, 1)), _ct);
        Assert.Contains("20260101-000101", Backups());
        Assert.Equal(10 + notBackups.Length, Backups().Length);
    }

    [LinuxFact]
    public async Task Links_and_special_files_are_never_followed()
    {
        var modsJson = await InstallOldMods();
        var secret = Path.Combine(_temp, "secret");
        Write(Path.Combine(secret, "key"), "key");
        var links = new[] { Path.Combine(_paths.UserMods, "hand", "folder"), Path.Combine(_paths.Profiles, "folder") };
        foreach (var link in links) Directory.CreateSymbolicLink(link, secret);
        File.CreateSymbolicLink(Path.Combine(_paths.UserMods, "hand", "dead"), "../nowhere");
        MakePipe(Path.Combine(_paths.UserMods, "hand", "pipe"));
        MakePipe(Path.Combine(_paths.Profiles, "pipe"));
        _server.Healthy.Enqueue(false);
        // The bad mods put a link where user/mods was.
        _server.OnStart = () =>
        {
            if (_server.Calls.Count(c => c == "start") > 1) return;
            Directory.Move(_paths.UserMods, Path.Combine(_temp, "moved"));
            Directory.CreateSymbolicLink(_paths.UserMods, secret);
        };

        await Failure(ServerPlan()).WaitAsync(TimeSpan.FromSeconds(20));

        Assert.Equal(["key=key"], Tree(secret));
        Assert.Null(new DirectoryInfo(_paths.UserMods).LinkTarget);
        Assert.Equal(secret, new FileInfo(links[0]).LinkTarget);
        Assert.Equal("../nowhere", new FileInfo(Path.Combine(_paths.UserMods, "hand", "dead")).LinkTarget);
        Assert.False(File.Exists(Path.Combine(_paths.UserMods, "hand", "pipe")));
        Assert.True(File.Exists(Path.Combine(_paths.Profiles, "pipe")));
        var backup = Path.Combine(_paths.Backups, "20260101-000100");
        Assert.Equal(secret, new FileInfo(Path.Combine(backup, "profiles", "folder")).LinkTarget);
        Assert.False(File.Exists(Path.Combine(backup, "profiles", "pipe")));
        Assert.Equal(modsJson, File.ReadAllBytes(_paths.ModsJson));
        Assert.Equal("a1", File.ReadAllText(Path.Combine(_paths.UserMods, "a", "a.dll")));
    }

    [LinuxTheory]
    [InlineData("mods")]
    [InlineData("profiles")]
    public async Task Linked_folder_is_not_backed_up_through_the_link(string name)
    {
        await InstallOldMods();
        var folder = Path.Combine(_paths.SptDir, "user", name);
        Directory.Move(folder, Path.Combine(_temp, "elsewhere"));
        Directory.CreateSymbolicLink(folder, Path.Combine(_temp, "elsewhere"));

        Assert.Equal($"The backup could not be made: user/{name} is a link. No mods were changed. SPT is running again.", await Failure(ServerPlan()));

        Assert.Equal(["stop", "start", "wait 00:03:00"], _server.Calls);
        Assert.Empty(Backups());
        Assert.False(File.Exists(ChangeJson));
    }

    // ---- Helpers ----

    private string[] DataEntries() => Directory.GetFileSystemEntries(_paths.DataDir)
        .Select(f => Path.GetFileName(f)).Where(n => n != "backups").Order(StringComparer.Ordinal).ToArray();

    private static void MakePipe(string path)
    {
        using var mkfifo = Process.Start("mkfifo", [path]);
        mkfifo.WaitForExit();
        Assert.Equal(0, mkfifo.ExitCode);
    }

    // The disk as it is at one moment, which is what a killed manager leaves behind.
    private string Frozen => _temp + "-frozen";

    private void Freeze()
    {
        if (!Directory.Exists(Frozen)) CopyFolder(_temp, Frozen);
    }

    private async Task KillDuring(Action arm, ChangePlan plan)
    {
        arm();
        try
        {
            await _runner.ApplyAsync(plan, _ct);
        }
        catch (ChangeFailedException)
        {
        }
        Assert.True(Directory.Exists(Frozen), "The moment to freeze never came.");
        Directory.Delete(_temp, true);
        CopyFolder(Frozen, _temp);
        Directory.Delete(Frozen, true);
        _files.Before = _files.After = null;
        _backups.Before = _backups.After = null;
        _server.State = ServerState.Stopped;
        _server.OnStart = _server.OnStop = _server.OnWait = null;
        _server.Calls.Clear();
        _pack.Calls.Clear();
        Assert.True(File.Exists(ChangeJson));
    }

    private void Recover(byte[] modsJson)
    {
        var calls = _server.Calls.Count;
        _pack.Calls.Clear();
        var runner = NewRunner();

        runner.RecoverInterrupted();

        AssertOldModsAreBack(modsJson);
        Assert.False(File.Exists(ChangeJson));
        Assert.Equal("A mod change was interrupted. The previous mods are back. SPT was not running yet.", runner.LastError);
        Assert.False(runner.Busy);
        Assert.Equal(["1,2"], _pack.Calls);
        Assert.Equal(calls, _server.Calls.Count);
        runner.RecoverInterrupted(); // Nothing left to do.
        AssertOldModsAreBack(modsJson);
    }

    private static void CopyFolder(string from, string to)
    {
        Directory.CreateDirectory(to);
        foreach (var file in Directory.GetFiles(from)) File.Copy(file, Path.Combine(to, Path.GetFileName(file)));
        foreach (var folder in Directory.GetDirectories(from)) CopyFolder(folder, Path.Combine(to, Path.GetFileName(folder)));
    }

    /// <summary>The real mod files, with a moment before and after each call.</summary>
    private sealed class HookedFiles(IModFiles real) : IModFiles
    {
        public List<string> Calls { get; } = [];
        public Action<string>? Before { get; set; }
        public Action<string>? After { get; set; }

        public InstalledMod Install(InstalledMod details, string archive, IReadOnlyList<InstalledMod> installed) =>
            Call($"install {details.ModId}", () => real.Install(details, archive, installed));

        public void Remove(InstalledMod mod) => Call($"remove {mod.ModId}", () =>
        {
            real.Remove(mod);
            return true;
        });

        public void RefuseTaken(int modId, ModLayout layout, IReadOnlyList<InstalledMod> installed, IReadOnlyList<InstalledMod> removed) => real.RefuseTaken(modId, layout, installed, removed);

        public IReadOnlyList<string> AddedByHand(IReadOnlyList<InstalledMod> installed) => real.AddedByHand(installed);

        private T Call<T>(string name, Func<T> action)
        {
            Before?.Invoke(name);
            Calls.Add(name);
            var result = action();
            After?.Invoke(name);
            return result;
        }
    }

    /// <summary>Real backups, with a moment before and after each rename. Renames count from 1 in every restore.</summary>
    private sealed class RiggedBackups(ManagerPaths paths, TimeProvider time) : BackupService(paths, time)
    {
        private int _count;

        public Action<int>? Before { get; set; }
        public Action<int>? After { get; set; }

        protected override void Rename(string from, string to)
        {
            var number = ++_count;
            Before?.Invoke(number);
            base.Rename(from, to);
            After?.Invoke(number);
        }
    }

    private sealed class PackSpy : IModsChanged
    {
        public List<string> Calls { get; } = [];
        public Exception? Error { get; set; }

        public void ModsChanged(IReadOnlyList<InstalledMod> mods)
        {
            if (Error is not null) throw Error;
            Calls.Add(string.Join(',', mods.Select(m => m.ModId).Order()));
        }
    }

    private sealed class FakeServer : IServerProcess
    {
        public List<string> Calls { get; } = [];
        public Queue<bool> Healthy { get; } = new();
        public ServerState StateAfterStop { get; set; } = ServerState.Stopped;
        public ServerState StateWhenUnhealthy { get; set; } = ServerState.Starting;
        public Action? OnStop { get; set; }
        public Action? OnStart { get; set; }
        public Action? OnWait { get; set; }

        public ServerState State { get; set; } = ServerState.Stopped;
        public DateTimeOffset? RunningSince => null;
        public bool ModsRejected { get; set; }
        public string? RejectionReason { get; set; }
        public string? StartError => null;
        public bool TakeOverLeftover() => false;
        public IReadOnlyList<string> Log => [];

        public Task StartAsync(CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            Calls.Add("start");
            State = ServerState.Starting;
            OnStart?.Invoke();
            return Task.CompletedTask;
        }

        public Task StopAsync(CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            Calls.Add("stop");
            OnStop?.Invoke();
            State = StateAfterStop;
            return Task.CompletedTask;
        }

        public Task<bool> WaitUntilHealthyAsync(TimeSpan limit, CancellationToken ct)
        {
            Calls.Add($"wait {limit}");
            OnWait?.Invoke();
            ct.ThrowIfCancellationRequested();
            if (Healthy.TryDequeue(out var healthy) && !healthy)
            {
                State = StateWhenUnhealthy;
                return Task.FromResult(false);
            }
            State = ServerState.Running;
            return Task.FromResult(true);
        }
    }

    private sealed class SettableTime : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
        public Exception? Error { get; set; }
        public override DateTimeOffset GetUtcNow() => Error is null ? Now : throw Error;
    }
}
