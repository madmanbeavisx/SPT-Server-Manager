using Manager.Core;
using Manager.Core.Install;
using Manager.Core.Mods;
using Manager.Core.Server;

namespace Manager.Tests;

public sealed class SptUpdateTests : IDisposable
{
    private readonly string _temp = Directory.CreateTempSubdirectory("update-").FullName;
    private readonly FakeSptFile _file = new("5.0.1", ("SPT_Runtime/SPT_Data/configs/new.json", "new"), ("SPT_Runtime/user/readme.txt", "shipped"));
    private bool _running;
    private long _free = long.MaxValue;
    private int _movesLeft = int.MaxValue;
    private Action<string, string>? _moved;

    public SptUpdateTests()
    {
        Write("spt/SPT.Server.exe", "old");
        Write("spt/SPT.Server.Linux", "old");
        Write("spt/SPT.Server.deps.json", """{"libraries":{"SPT.Server/5.0.0-RELEASE":{}}}""");
        Write("spt/SPT_Data/configs/core.json", "old");
        Write("spt/user/profiles/a.json", "before");
        Write("spt/user/mods/mod/mod.dll", "before");
        Write("data/original-configs/core.json", "old original");
    }

    public void Dispose() => Directory.Delete(_temp, true);

    private ManagerPaths Paths => new(Path.Combine(_temp, "spt"), Path.Combine(_temp, "data"));
    private BackupService Backups => new(Paths, new FakeTime());
    private SptUpdate Update => new(Paths, _file.Source(Paths.DataDir), Backups, _ => _running, _ => _free, MoveAsync);

    private Task MoveAsync(string from, string to)
    {
        if (_movesLeft-- <= 0) throw new Cut();
        Directory.Move(from, to);
        _moved?.Invoke(from, to);
        return Task.CompletedTask;
    }

    private sealed class Cut : Exception;

    private void Write(string path, string text)
    {
        var file = Path.Combine(_temp, path);
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        File.WriteAllText(file, text);
    }

    private string Read(string path) => File.ReadAllText(Path.Combine(_temp, path));

    private void AssertComplete(string version, string profile)
    {
        Assert.Equal(version, SptVersions.Installed(Paths.SptDir));
        Assert.Equal(profile, Read("spt/user/profiles/a.json"));
        Assert.Equal("before", Read("spt/user/mods/mod/mod.dll"));
        Assert.Equal(version == "5.0.1", File.Exists(Path.Combine(_temp, "data/original-configs/new.json")));
        Assert.Equal(version == "5.0.0", Read("data/original-configs/core.json") == "old original");
    }

    [WindowsFact]
    public async Task A_file_of_the_new_SPT_that_is_held_does_not_keep_the_old_one_from_coming_back()
    {
        await PreparedAsync();
        await Update.RecoverAsync();
        Update.Fail("It crashed.");
        FileStream? held = null;
        _moved = (_, to) =>
        {
            if (to == Paths.SptDir + ".new") held = File.OpenRead(Path.Combine(to, "SPT.Server.exe"));
        };

        using (new Closer(() => held?.Dispose())) await Update.RecoverAsync();

        AssertComplete("5.0.0", "before");
        Assert.StartsWith("SPT could not be updated", Update.TakeMessage());
    }

    [WindowsFact]
    public async Task A_mod_file_that_is_held_for_a_moment_is_waited_for()
    {
        await PreparedAsync();
        await Update.RecoverAsync();
        Update.RememberBackup(Backups.Create(default));
        Update.Fail("It crashed.");
        _moved = (from, to) =>
        {
            if (from != Paths.SptDir + ".old") return;
            var held = File.OpenRead(Path.Combine(to, "user/mods/mod/mod.dll"));
            _ = Task.Delay(1000).ContinueWith(_ => held.Dispose(), TaskScheduler.Default);
        };

        await Update.RecoverAsync();

        AssertComplete("5.0.0", "before");
    }

    [Fact]
    public async Task Profiles_in_a_half_made_folder_are_never_deleted()
    {
        await PreparedAsync();
        _movesLeft = 2; // The profiles are in the new SPT, and the old one has moved away.
        await Assert.ThrowsAsync<Cut>(() => Update.RecoverAsync());
        Assert.False(Directory.Exists(Paths.SptDir));
        File.Delete(Path.Combine(Paths.DataDir, "spt-update.json"));

        var setup = new NewSpt(Paths.SptDir, Paths.DataDir, _file.Source(Paths.DataDir), _ => _free);
        await Assert.ThrowsAsync<InstallFailedException>(() => setup.SetUpAsync(_ => { }, default));

        Assert.Equal("before", Read("spt.new/user/profiles/a.json"));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(2)]
    [InlineData(4)]
    public async Task A_new_setup_first_ends_an_update_that_was_cut_off(int moves)
    {
        await PreparedAsync();
        _movesLeft = moves;
        await Assert.ThrowsAsync<Cut>(() => Update.RecoverAsync());
        _movesLeft = int.MaxValue;

        await Update.SettleAsync();

        AssertComplete("5.0.1", "before");
        Assert.False(File.Exists(Path.Combine(Paths.DataDir, "spt-update.json")));
    }

    private sealed class Closer(Action close) : IDisposable
    {
        public void Dispose() => close();
    }

    private async Task PreparedAsync() => await Update.PrepareAsync("5.0.0", "5.0.1", _ => { }, default);

    [Fact]
    public async Task Preparing_leaves_the_old_SPT_alone()
    {
        await PreparedAsync();
        AssertComplete("5.0.0", "before");
    }

    [Fact]
    public async Task The_new_SPT_gets_the_profiles_and_mods()
    {
        await PreparedAsync();
        await Update.RecoverAsync();

        AssertComplete("5.0.1", "before");
        Assert.True(Update.IsTrying);
        Assert.True(Directory.Exists(Paths.SptDir + ".old"));

        Update.Finish();
        Assert.False(Update.IsTrying);
        Assert.Equal(["data", "spt", "spt.old"], Directory.GetDirectories(_temp).Select(f => Path.GetFileName(f)!).Order());
        await Update.RecoverAsync();
        AssertComplete("5.0.1", "before");
    }

    [Fact]
    public async Task The_old_SPT_is_kept_until_the_next_update()
    {
        await PreparedAsync();
        await Update.RecoverAsync();
        Update.Finish();
        Assert.Equal("5.0.0", SptVersions.Installed(Paths.SptDir + ".old"));

        await Update.PrepareAsync("5.0.1", "5.0.2", _ => { }, default);
        Assert.False(Directory.Exists(Paths.SptDir + ".old"));
    }

    [Fact]
    public async Task An_old_SPT_that_was_played_on_is_not_deleted()
    {
        Write("spt.old/user/profiles/b.json", "somebody's");
        Assert.Contains("spt.old", (await Assert.ThrowsAsync<InstallFailedException>(PreparedAsync)).Message);
        Assert.Equal("somebody's", Read("spt.old/user/profiles/b.json"));
    }

    [Theory]
    [InlineData(0), InlineData(1), InlineData(2), InlineData(3), InlineData(4)]
    public async Task A_swap_that_is_cut_off_is_finished_at_the_next_start(int moves)
    {
        await PreparedAsync();
        _movesLeft = moves;
        await Assert.ThrowsAsync<Cut>(() => Update.RecoverAsync());
        _movesLeft = int.MaxValue;

        await Update.RecoverAsync();

        AssertComplete("5.0.1", "before");
    }

    [Theory]
    [InlineData(0), InlineData(1), InlineData(2), InlineData(3), InlineData(4), InlineData(5), InlineData(6)]
    public async Task Going_back_that_is_cut_off_is_finished_at_the_next_start(int moves)
    {
        await PreparedAsync();
        await Update.RecoverAsync();
        Update.RememberBackup(Backups.Create(default));
        Write("spt/user/profiles/a.json", "after"); // By the new SPT, which the old one may not be able to read.
        Write("spt/user/mods/mod/mod.dll", "after");
        Update.Fail("It does not run.");
        _movesLeft = moves;
        await Assert.ThrowsAsync<Cut>(() => Update.RecoverAsync());
        _movesLeft = int.MaxValue;

        await Update.RecoverAsync();

        AssertComplete("5.0.0", "before");
        var backup = Assert.Single(Directory.GetDirectories(Paths.Backups));
        Assert.Equal("after", File.ReadAllText(Path.Combine(backup, "profiles-after", "a.json")));
        Assert.StartsWith("SPT could not be updated to 5.0.1, so 5.0.0 is back. It does not run.", Update.TakeMessage());
        Assert.Null(Update.TakeMessage());
        Assert.False(Directory.Exists(Paths.SptDir + ".new"));
    }

    [Fact]
    public async Task Going_back_can_be_done_twice()
    {
        await PreparedAsync();
        await Update.RecoverAsync();
        Update.RememberBackup(Backups.Create(default));
        Write("spt/user/profiles/a.json", "after");
        Update.Fail("It does not run.");
        var plan = Read("data/spt-update.json");
        await Update.RecoverAsync();
        Write("data/spt-update.json", plan); // As if it was cut off before it wrote down that it was done.

        await Update.RecoverAsync();

        AssertComplete("5.0.0", "before");
        var backup = Assert.Single(Directory.GetDirectories(Paths.Backups));
        Assert.Equal("after", File.ReadAllText(Path.Combine(backup, "profiles-after", "a.json")));
    }

    [Fact]
    public async Task Without_a_start_of_the_new_SPT_the_profiles_stay_as_they_are()
    {
        await PreparedAsync();
        await Update.RecoverAsync();
        Update.Fail("No start.");
        await Update.RecoverAsync();
        AssertComplete("5.0.0", "before");
    }

    [Theory]
    [InlineData(0), InlineData(1), InlineData(2), InlineData(3), InlineData(4)]
    public async Task A_held_file_brings_the_old_SPT_back(int free)
    {
        await PreparedAsync();
        var left = free;
        var held = new SptUpdate(Paths, _file.Source(Paths.DataDir), Backups, _ => false, _ => _free, (from, to) =>
        {
            if (left-- == 0) throw new IOException("The file is in use.");
            Directory.Move(from, to);
            return Task.CompletedTask;
        });

        await held.RecoverAsync();

        AssertComplete("5.0.0", "before");
        Assert.Contains("The file is in use.", held.TakeMessage());
    }

    [Fact]
    public async Task Nothing_is_moved_while_SPT_runs()
    {
        await PreparedAsync();
        _running = true;
        Assert.Contains("still running", (await Assert.ThrowsAsync<InstallFailedException>(() => Update.RecoverAsync())).Message);
        AssertComplete("5.0.0", "before");
    }

    [Fact]
    public async Task A_full_disk_is_told_before_the_download()
    {
        _free = 1024;
        Assert.Contains("free space", (await Assert.ThrowsAsync<InstallFailedException>(PreparedAsync)).Message);
        Assert.Equal(0, _file.Requests);
    }

    [Fact]
    public async Task A_backup_from_before_the_new_SPT_is_not_replaced()
    {
        await PreparedAsync();
        await Update.RecoverAsync();
        Update.RememberBackup("first");
        Assert.Equal("first", Update.Backup);
    }
}
