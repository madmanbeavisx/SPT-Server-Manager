using System.Diagnostics;
using System.Runtime.InteropServices;
using Manager.Core.Forge;
using Manager.Core.Mods;
using Manager.Core.Server;

namespace Manager.Tests;

/// <summary>How the previous mods are put back, and what is said when that goes wrong.</summary>
public sealed partial class ModChangeTests
{
    private const string NotStarted = "SPT did not start with the changed mods.";

    private string UserDir => Path.Combine(_paths.SptDir, "user");

    private static string[] Names(string folder) =>
        Directory.GetFileSystemEntries(folder).Select(f => Path.GetFileName(f)).Order(StringComparer.Ordinal).ToArray();

    // Full: mods aside, mods in, client aside, client in, mods.json. Client only: the last three.
    public static TheoryData<bool, int> Renames()
    {
        var rows = new TheoryData<bool, int>();
        for (var number = 1; number <= 5; number++) rows.Add(false, number);
        for (var number = 1; number <= 3; number++) rows.Add(true, number);
        return rows;
    }

    private ChangePlan BadPlan(bool clientOnly)
    {
        if (!clientOnly)
        {
            _server.Healthy.Enqueue(false);
            return ServerPlan();
        }
        _files.After = name => { if (name == "install 4") throw new IOException("Disk trouble."); };
        return Plan(Change(ChangeKind.Update, 2, "2.0.0"), Change(ChangeKind.Install, 4, "1.0.0"));
    }

    [Theory]
    [MemberData(nameof(Renames))]
    public async Task Failed_rename_leaves_everything_as_it_was(bool clientOnly, int failing)
    {
        var modsJson = await InstallOldMods();
        var plan = BadPlan(clientOnly);
        string[] server = [], client = [];
        byte[] list = [];
        _backups.Before = number =>
        {
            if (number == 1) (server, client, list) = (ServerMods(), ClientMods(), File.ReadAllBytes(_paths.ModsJson));
            if (number == failing) throw new IOException("Rename refused.");
        };

        var message = await Failure(plan);

        var backup = clientOnly ? Path.Combine(_paths.DataDir, "client-undo") : Path.Combine(_paths.Backups, "20260101-000100");
        Assert.Equal((clientOnly ? "Installing Mod 4 failed: Disk trouble." : NotStarted)
            + $" The previous mods could not be put back: Rename refused. The backup is in {backup}. Restart the manager to try again. "
            + (clientOnly ? "SPT is running." : "SPT is stopped."), message);
        Assert.Equal(server, ServerMods());
        Assert.Equal(client, ClientMods());
        Assert.Contains("2/BepInEx/plugins/c.dll=" + (clientOnly ? "c2" : "c1"), client);
        Assert.Equal(list, File.ReadAllBytes(_paths.ModsJson));
        Assert.NotEqual(modsJson, list);
        Assert.Equal(["mods", "profiles"], Names(UserDir));
        Assert.DoesNotContain(DataEntries(), n => n.Contains(".restore") || n.Contains(".old"));
        AssertProfilesUntouched();

        _backups.Before = null;
        _server.State = ServerState.Stopped;
        Recover(modsJson);
    }

    [Theory]
    [MemberData(nameof(Renames))]
    public async Task Kill_around_any_rename_is_undone(bool clientOnly, int number)
    {
        var modsJson = await InstallOldMods();
        var plan = BadPlan(clientOnly);

        await KillDuring(() => _backups.Before = n => { if (n == number) Freeze(); }, plan);

        Assert.Equal(clientOnly || number != 2, Directory.Exists(_paths.UserMods));
        Assert.Equal(number != (clientOnly ? 2 : 4), Directory.Exists(Path.Combine(_paths.DataDir, "client")));
        Recover(modsJson);
        Assert.Equal(["mods", "profiles"], Names(UserDir));
        Assert.DoesNotContain(DataEntries(), n => n.Contains(".restore") || n.Contains(".old"));
    }

    [Theory]
    [InlineData(false, 5)]
    [InlineData(true, 3)]
    public async Task Kill_after_the_last_rename_is_undone_again(bool clientOnly, int last)
    {
        var modsJson = await InstallOldMods();
        var plan = BadPlan(clientOnly);

        await KillDuring(() => _backups.After = n => { if (n == last) Freeze(); }, plan);

        AssertOldModsAreBack(modsJson);
        Recover(modsJson);
        Assert.Equal(["mods", "profiles"], Names(UserDir));
    }

    [Fact]
    public async Task Missing_mods_folder_and_a_broken_backup_keep_the_folder_set_aside()
    {
        await InstallOldMods();
        await KillDuring(() => _backups.Before = n => { if (n == 2) Freeze(); }, BadPlan(false));
        Directory.Delete(Path.Combine(_paths.Backups, "20260101-000100", "mods"), true);

        Assert.Throws<ChangeFailedException>(NewRunner().RecoverInterrupted);

        var aside = Assert.Single(Directory.GetDirectories(UserDir, "mods.old-*"));
        Assert.Contains("a/a.dll=a2", Tree(aside));
        Assert.True(File.Exists(ChangeJson));
    }

    [Fact]
    public async Task Start_without_an_interrupted_change_clears_what_an_undo_left_behind()
    {
        var modsJson = await InstallOldMods();
        Write($"{_paths.UserMods}.old-{Guid.NewGuid():N}/x/x.dll", "x");
        Write($"{_paths.UserMods}.restore-{Guid.NewGuid():N}/x/x.dll", "x");
        Write(Path.Combine(UserDir, "mods.old-mine", "x.dll"), "x");

        var runner = NewRunner();
        runner.RecoverInterrupted();

        Assert.Equal(["mods", "mods.old-mine", "profiles"], Names(UserDir));
        Assert.Null(runner.LastError);
        AssertOldModsAreBack(modsJson);
    }

    [LinuxFact]
    public async Task Links_directly_in_the_mods_folder_survive_the_undo()
    {
        await InstallOldMods();
        var secret = Path.Combine(_temp, "secret");
        Write(Path.Combine(secret, "key"), "key");
        Directory.CreateSymbolicLink(Path.Combine(_paths.UserMods, "folderlink"), secret);
        File.CreateSymbolicLink(Path.Combine(_paths.UserMods, "filelink"), Path.Combine(secret, "key"));
        File.CreateSymbolicLink(Path.Combine(_paths.UserMods, "deadlink"), "../nowhere");
        Run("chmod", "2771", _paths.UserMods);
        _server.Healthy.Enqueue(false);

        Assert.Equal(NotStarted + " The previous mods are back. SPT is running again.", await Failure(ServerPlan()));

        Assert.Equal(["a", "deadlink", "filelink", "folderlink", "hand"], Names(_paths.UserMods));
        Assert.Equal(secret, new FileInfo(Path.Combine(_paths.UserMods, "folderlink")).LinkTarget);
        Assert.Equal(Path.Combine(secret, "key"), new FileInfo(Path.Combine(_paths.UserMods, "filelink")).LinkTarget);
        Assert.Equal("../nowhere", new FileInfo(Path.Combine(_paths.UserMods, "deadlink")).LinkTarget);
        Assert.Equal(["key=key"], Tree(secret));
        Assert.Equal("2771", Run("stat", "-c", "%a", _paths.UserMods));
        Assert.Equal(["mods", "profiles"], Names(UserDir));
    }

    // ---- Two users ----

    [TwoUsersFact]
    public async Task Undo_works_next_to_a_folder_only_SPTs_user_can_change()
    {
        const string group = "sptsm-test", spt = "sptsm-test-spt", manager = "sptsm-test-mgr";
        Run("groupadd", "-f", group);
        foreach (var user in new[] { spt, manager })
            if (!File.ReadLines("/etc/passwd").Any(l => l.StartsWith(user + ":", StringComparison.Ordinal)))
                Run("useradd", "-M", "-g", group, user);
        var gid = Run("id", "-g", spt);
        var managerId = Run("id", "-u", manager);

        await InstallOldMods();
        var oldList = File.ReadAllBytes(_paths.ModsJson);
        Run("chown", "-R", $"{manager}:{group}", _temp);
        Run("chmod", "755", _temp);
        Run("chmod", "2775", UserDir, _paths.UserMods);

        AsSpt("mkdir m_cache && echo -n old > m_cache/state");
        var backup = AsManager(() => new BackupService(_paths, _time).Create(_ct));
        AsManager(() =>
        {
            File.WriteAllText(Path.Combine(_paths.UserMods, "a", "a.dll"), "a2");
            File.WriteAllText(ChangeJson, $$"""{"Backup":"{{backup}}","ClientOnly":false}""");
            return true;
        });
        AsSpt("echo -n new > m_cache/state && mkdir n_cache && echo -n x > n_cache/x");
        Assert.Equal($"2755 {Run("id", "-u", spt)}", Run("stat", "-c", "%a %u", Path.Combine(_paths.UserMods, "n_cache")));
        AsManager(() => Assert.Throws<UnauthorizedAccessException>(() => File.Delete(Path.Combine(_paths.UserMods, "n_cache", "x"))));

        var runner = NewRunner();
        AsManager(() =>
        {
            runner.RecoverInterrupted();
            return true;
        });

        Assert.Equal("A mod change was interrupted. The previous mods are back. SPT was not running yet.", runner.LastError);
        Assert.False(File.Exists(ChangeJson));
        Assert.Equal([.. OldServerMods, "m_cache/state=old"], ServerMods());
        Assert.Equal(oldList, File.ReadAllBytes(_paths.ModsJson));
        Assert.Equal($"2775 {managerId} {gid}", Run("stat", "-c", "%a %u %g", _paths.UserMods));
        AsSpt("mkdir fresh && echo -n x > fresh/x && echo -n x > m_cache/more");

        // What the manager may not delete stays aside, and does no harm. A later start tries again.
        Assert.Single(Directory.GetDirectories(UserDir, "mods.old-*"));
        NewRunner().RecoverInterrupted();
        Assert.Equal(["mods", "profiles"], Names(UserDir));

        void AsSpt(string script) => Run("setpriv", "--reuid", spt, "--regid", group, "--clear-groups",
            "sh", "-c", $"umask 022 && cd '{_paths.UserMods}' && {script}");

        // The kernel checks file access by a thread's file user, and drops root's file rights when that is not root.
        T AsManager<T>(Func<T> action)
        {
            T result = default!;
            Exception? error = null;
            var thread = new Thread(() =>
            {
                SetFsGid(uint.Parse(gid));
                SetFsUid(uint.Parse(managerId));
                var umask = Umask(2); // As the container's entrypoint sets it.
                try
                {
                    result = action();
                }
                catch (Exception e)
                {
                    error = e;
                }
                finally
                {
                    Umask(umask);
                }
            });
            thread.Start();
            thread.Join();
            return error is null ? result : throw new InvalidOperationException("As the manager's user: " + error.Message, error);
        }
    }

    [DllImport("libc.so.6", EntryPoint = "setfsuid")]
    private static extern int SetFsUid(uint id);

    [DllImport("libc.so.6", EntryPoint = "setfsgid")]
    private static extern int SetFsGid(uint id);

    [DllImport("libc.so.6", EntryPoint = "umask")]
    private static extern uint Umask(uint mask);

    private static string Run(string program, params string[] args)
    {
        using var process = Process.Start(new ProcessStartInfo(program, args) { RedirectStandardOutput = true, RedirectStandardError = true })!;
        var output = process.StandardOutput.ReadToEnd();
        var errors = process.StandardError.ReadToEnd();
        process.WaitForExit();
        Assert.True(process.ExitCode == 0, $"{program} {string.Join(' ', args)}: {errors}");
        return output.Trim();
    }

    // ---- What is said ----

    [Fact]
    public async Task Failed_download_says_what_is_still_running()
    {
        var modsJson = await InstallOldMods();
        _forge.OnDownload = _ => throw new ForgeUnavailableException("The Forge can't be reached.");

        Assert.Equal("Downloading Mod 3 failed: The Forge can't be reached. No mods were changed. SPT is running.", await Failure(ServerPlan()));

        AssertOldModsAreBack(modsJson);
    }

    [Fact]
    public async Task Pack_trouble_after_an_undo_is_added()
    {
        await InstallOldMods();
        _server.Healthy.Enqueue(false);
        _pack.Error = new IOException("Disk trouble.");

        Assert.Equal(NotStarted + " The previous mods are back. The files for players could not be updated: Disk trouble. SPT is running again.",
            await Failure(ServerPlan()));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Change_json_that_stays_is_reported_for_what_it_means(bool healthy)
    {
        var modsJson = await InstallOldMods();
        _server.Healthy.Enqueue(healthy);
        // A folder of that name cannot be deleted as a file.
        _server.OnWait = () =>
        {
            if (Directory.Exists(ChangeJson)) return;
            File.Delete(ChangeJson);
            Directory.CreateDirectory(ChangeJson);
        };

        var message = await Failure(ServerPlan());

        Assert.Matches(healthy
            ? @"^change\.json could not be deleted: .+\. The mods were changed, but the next start will undo that\. SPT is running again\.$"
            : @"^SPT did not start with the changed mods\. The previous mods are back\. change\.json could not be deleted: .+\. The next start puts them back once more\. SPT is running again\.$",
            message);
        Assert.True(_runner.UndoUnfinished);
        Assert.Equal([healthy ? "1,2,3" : "1,2"], _pack.Calls);
        if (!healthy) AssertOldModsAreBack(modsJson);
    }

    [Fact]
    public async Task Unfinished_undo_is_only_reported_while_no_change_runs()
    {
        await InstallOldMods();
        Assert.False(_runner.UndoUnfinished);
        _files.Before = _ => Assert.Equal((true, false), (File.Exists(ChangeJson), _runner.UndoUnfinished));

        await _runner.ApplyAsync(ServerPlan(), _ct);
        Assert.False(_runner.UndoUnfinished);

        Write(ChangeJson, "{}");
        Assert.True(_runner.UndoUnfinished);
    }
}

/// <summary>Needs Linux and root, to make two users.</summary>
public sealed class TwoUsersFactAttribute : FactAttribute
{
    public TwoUsersFactAttribute() => Skip =
        OperatingSystem.IsLinux() && Environment.IsPrivilegedProcess && File.Exists("/usr/sbin/useradd") && File.Exists("/usr/bin/setpriv")
            ? null : "Needs root on Linux, with useradd and setpriv.";
}
