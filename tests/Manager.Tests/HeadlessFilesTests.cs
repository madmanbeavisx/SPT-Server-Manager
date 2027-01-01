using Manager.Core.Headless;

namespace Manager.Tests;

/// <summary>A made-up game with every part that a real one has.</summary>
internal static class SmallGame
{
    public const string Metadata = "EscapeFromTarkov_Data/il2cpp_data/Metadata/global-metadata.dat";

    public static readonly string[] Needed =
    [
        "EscapeFromTarkov.exe", "GameAssembly.dll", Metadata, "BepInEx/core/BepInEx.Core.dll", "BepInEx/plugins/sptushonka/SPTushonka.Core.dll",
    ];

    private static readonly string[] Shared =
    [
        "EscapeFromTarkov_Data/level1", "EscapeFromTarkov_Data/Plugins/x86_64/a.dll", "EscapeFromTarkov_Data/Resources/r.dat",
        "EscapeFromTarkov_Data/StreamingAssets/Windows/maps/map.bundle",
    ];

    private static readonly string[] NotForClients =
    [
        "tushonka.log", "SPT.Launcher.lnk", "Fika-Installer.exe", "BepInEx/plugins/Other/other.dll", "BepInEx/config/other.cfg",
        "SPT_Runtime/user/profiles/me.json", "Logs/x.log",
    ];

    public static string Make(string folder)
    {
        foreach (var file in Needed.Concat(Shared).Concat(NotForClients).Append("winhttp.dll").Append("doorstop_config.ini").Append("dotnet/coreclr.dll"))
        {
            Directory.CreateDirectory(Path.GetDirectoryName(Path.Combine(folder, file))!);
            File.WriteAllText(Path.Combine(folder, file), "original " + file);
        }
        return folder;
    }

    /// <summary>Every file with its text. Links are not followed.</summary>
    public static Dictionary<string, string> Snapshot(string folder) =>
        Directory.EnumerateFiles(folder, "*", new EnumerationOptions { RecurseSubdirectories = true, AttributesToSkip = FileAttributes.ReparsePoint })
            .ToDictionary(file => Path.GetRelativePath(folder, file).Replace('\\', '/'), File.ReadAllText);
}

public sealed class HeadlessFilesTests : IDisposable
{
    private readonly string _temp = Directory.CreateTempSubdirectory("headless-files-").FullName;
    private readonly string _game;
    private Drive _drive = new("NTFS", long.MaxValue);

    public HeadlessFilesTests() => _game = SmallGame.Make(Path.Combine(_temp, "game"));

    public void Dispose() => Manager.Core.Mods.LinkSafeFiles.Delete(_temp);

    private GameCopy Copy() => new(Path.Combine(_temp, "headless"), _ => _drive);
    private GameSource Source(string version = "5.0.0") => GameSource.Check(_game, "5.0.0", _ => version);

    private async Task<GameCopy> MadeAsync()
    {
        var copy = Copy();
        await copy.MakeAsync(Source(), new Reports(), default);
        return copy;
    }

    private sealed class Reports(Action<(long Done, long Total)>? also = null) : IProgress<(long Done, long Total)>
    {
        public (long Done, long Total) Last { get; private set; }

        public void Report((long Done, long Total) value)
        {
            Last = value;
            also?.Invoke(value);
        }
    }

    public static TheoryData<string> Needed => [.. SmallGame.Needed];

    [Theory, MemberData(nameof(Needed))]
    public void Needs_every_part(string file)
    {
        File.Delete(Path.Combine(_game, file));
        var error = Assert.Throws<HeadlessRefusedException>(() => Source());
        Assert.Contains(Path.GetFileName(file), error.Message);
    }

    [Theory]
    [InlineData("")]
    [InlineData("relative")]
    [InlineData(@"Z:\does\not\exist")]
    public void Needs_a_folder(string folder) =>
        Assert.Throws<HeadlessRefusedException>(() => GameSource.Check(folder, "5.0.0", _ => "5.0.0"));

    [Theory]
    [InlineData("5.0.1")]
    [InlineData(null)]
    public void Refuses_another_version(string? version)
    {
        var error = Assert.Throws<HeadlessRefusedException>(() => GameSource.Check(_game, "5.0.0", _ => version));
        Assert.Contains("5.0.0", error.Message);
        if (version is not null) Assert.Contains(version, error.Message);
    }

    [Fact]
    public async Task Copies_and_reports_progress()
    {
        var copy = Copy();
        Assert.False(copy.IsReady);
        var reports = new Reports();
        await copy.MakeAsync(Source(), reports, default);

        Assert.True(copy.IsReady);
        Assert.Equal("5.0.0", copy.Version);
        Assert.True(reports.Last.Total > 0);
        Assert.Equal(reports.Last.Total, reports.Last.Done);
        Assert.Equal("original EscapeFromTarkov_Data/level1", File.ReadAllText(Path.Combine(copy.Data, "level1")));
    }

    [Fact]
    public async Task A_cancelled_copy_is_not_ready_and_can_be_made_again()
    {
        using var cancel = new CancellationTokenSource();
        var copy = Copy();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => copy.MakeAsync(Source(), new Reports(now => { if (now.Done > 0) cancel.Cancel(); }), cancel.Token));
        Assert.False(copy.IsReady);

        await copy.MakeAsync(Source(), new Reports(), default);
        Assert.True(copy.IsReady);
    }

    [Fact]
    public async Task Copying_again_takes_what_changed_and_removes_what_is_gone()
    {
        var copy = await MadeAsync();
        File.WriteAllText(Path.Combine(_game, "EscapeFromTarkov_Data", "level1"), "a newer level");
        File.Delete(Path.Combine(_game, "EscapeFromTarkov_Data", "Resources", "r.dat"));
        await copy.MakeAsync(Source(), new Reports(), default);

        Assert.Equal("a newer level", File.ReadAllText(Path.Combine(copy.Data, "level1")));
        Assert.False(File.Exists(Path.Combine(copy.Data, "Resources", "r.dat")));
    }

    [WindowsFact]
    public async Task A_folder_that_is_gone_from_the_copy_does_not_keep_clients_from_being_made()
    {
        var copy = await MadeAsync();
        Directory.CreateDirectory(Path.Combine(copy.Data, "il2cpp_data", "Metadata")); // As an interrupted or foreign copy leaves it.
        Directory.CreateDirectory(Path.Combine(copy.Data, "Old", "Deep"));

        await MadeAsync();

        Assert.False(Directory.Exists(Path.Combine(copy.Data, "il2cpp_data")));
        Assert.False(Directory.Exists(Path.Combine(copy.Data, "Old")));
        new ClientFolder(copy, Guid.NewGuid()).Build();
    }

    [WindowsFact]
    public async Task Deleting_waits_for_a_file_that_Windows_still_holds()
    {
        var folder = new ClientFolder(await MadeAsync(), Guid.NewGuid());
        folder.Build();
        var held = new FileStream(Path.Combine(folder.Folder, "GameAssembly.dll"), FileMode.Open, FileAccess.Read, FileShare.Read);
        var delete = folder.DeleteAsync();
        await Task.Delay(300);
        Assert.False(delete.IsCompleted);
        held.Dispose();
        await delete;
        Assert.False(Directory.Exists(folder.Folder));
    }

    [WindowsFact]
    public async Task A_client_that_was_deleted_only_in_part_is_made_again()
    {
        var folder = new ClientFolder(await MadeAsync(), Guid.NewGuid());
        folder.Build();
        using (new FileStream(Path.Combine(folder.Folder, "GameAssembly.dll"), FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            var error = await Assert.ThrowsAsync<HeadlessRefusedException>(() => folder.DeleteAsync(TimeSpan.Zero));
            Assert.Contains("Try again", error.Message);
        }
        folder.Build();
        Assert.True(File.Exists(Path.Combine(folder.Folder, "BepInEx", "core", "BepInEx.Core.dll")));
    }

    [Fact]
    public async Task Needs_enough_space()
    {
        _drive = new("NTFS", 1);
        var error = await Assert.ThrowsAsync<HeadlessRefusedException>(() => Copy().MakeAsync(Source(), new Reports(), default));
        Assert.Contains("GB", error.Message);
        Assert.False(Directory.Exists(Copy().Data));
    }

    [Theory]
    [InlineData("FAT32")]
    [InlineData("exFAT")]
    public async Task Refuses_a_drive_without_links(string format)
    {
        _drive = new(format, long.MaxValue);
        var error = await Assert.ThrowsAsync<HeadlessRefusedException>(() => Copy().MakeAsync(Source(), new Reports(), default));
        Assert.Contains("NTFS", error.Message);
    }

    [Fact]
    public async Task Leaves_a_folder_alone_that_is_not_its_own()
    {
        var mine = Path.Combine(Copy().Folder, "holiday.jpg");
        Directory.CreateDirectory(Copy().Folder);
        File.WriteAllText(mine, "mine");
        var error = await Assert.ThrowsAsync<HeadlessRefusedException>(() => Copy().MakeAsync(Source(), new Reports(), default));
        Assert.Contains("shared", error.Message);
        Assert.Equal("mine", File.ReadAllText(mine));
    }

    [Fact]
    public async Task Refuses_to_copy_into_the_game_itself()
    {
        var copy = new GameCopy(Path.Combine(_game, "headless"), _ => _drive);
        await Assert.ThrowsAsync<HeadlessRefusedException>(() => copy.MakeAsync(Source(), new Reports(), default));
    }

    [WindowsFact]
    public async Task A_client_has_all_files_and_nothing_of_the_user()
    {
        var client = new ClientFolder(await MadeAsync(), Guid.NewGuid());
        client.Build();

        foreach (var file in SmallGame.Needed.Append("winhttp.dll").Append("dotnet/coreclr.dll").Append("EscapeFromTarkov_Data/level1")
            .Append("EscapeFromTarkov_Data/StreamingAssets/Windows/maps/map.bundle"))
            Assert.Equal("original " + file, File.ReadAllText(Path.Combine(client.Folder, file)));
        Assert.DoesNotContain(SmallGame.Snapshot(client.Folder).Keys, file =>
            file.Contains("ther") || file.Contains("Logs") || file.Contains("me.json") || file.EndsWith(".lnk") || file.Contains("Installer") || file.EndsWith(".log"));
    }

    [WindowsFact]
    public async Task A_client_has_its_own_metadata_and_program()
    {
        var copy = await MadeAsync();
        var (one, two) = (new ClientFolder(copy, Guid.NewGuid()), new ClientFolder(copy, Guid.NewGuid()));
        one.Build();
        two.Build();
        foreach (var file in new[] { SmallGame.Metadata, "GameAssembly.dll" })
        {
            File.WriteAllText(Path.Combine(one.Folder, file), "patched");
            Assert.Equal("original " + file, File.ReadAllText(Path.Combine(two.Folder, file)));
        }
        var third = new ClientFolder(copy, Guid.NewGuid());
        third.Build();
        Assert.Equal("original GameAssembly.dll", File.ReadAllText(Path.Combine(third.Folder, "GameAssembly.dll")));
    }

    [WindowsFact]
    public async Task Deleting_a_client_leaves_the_shared_copy_and_the_game()
    {
        var copy = await MadeAsync();
        var (shared, game) = (SmallGame.Snapshot(copy.Folder), SmallGame.Snapshot(_game));
        var (one, two) = (new ClientFolder(copy, Guid.NewGuid()), new ClientFolder(copy, Guid.NewGuid()));
        one.Build();
        two.Build();

        await one.DeleteAsync();

        Assert.False(Directory.Exists(one.Folder));
        Assert.Equal(game, SmallGame.Snapshot(_game));
        Assert.All(shared, file => Assert.Equal(file.Value, File.ReadAllText(Path.Combine(copy.Folder, file.Key))));
        Assert.True(File.Exists(Path.Combine(two.Folder, "EscapeFromTarkov_Data", "StreamingAssets", "Windows", "maps", "map.bundle")));
    }

    [WindowsFact]
    public async Task Building_again_after_a_new_copy_keeps_the_settings()
    {
        var copy = await MadeAsync();
        var client = new ClientFolder(copy, Guid.NewGuid());
        client.Build();
        var (settings, registry) = (Path.Combine(client.Folder, "BepInEx", "config", "mine.cfg"), Path.Combine(client.Folder, "SPT_Runtime", "user", "x.json"));
        foreach (var file in new[] { settings, registry })
        {
            Directory.CreateDirectory(Path.GetDirectoryName(file)!);
            File.WriteAllText(file, "mine");
        }
        File.WriteAllText(Path.Combine(_game, "GameAssembly.dll"), "a newer program");
        File.WriteAllText(Path.Combine(_game, "EscapeFromTarkov_Data", "level1"), "a newer level");
        await copy.MakeAsync(Source(), new Reports(), default);
        client.Build();

        Assert.Equal("a newer program", File.ReadAllText(Path.Combine(client.Folder, "GameAssembly.dll")));
        Assert.Equal("a newer level", File.ReadAllText(Path.Combine(client.Folder, "EscapeFromTarkov_Data", "level1")));
        Assert.Equal(("mine", "mine"), (File.ReadAllText(settings), File.ReadAllText(registry)));
    }

    [Fact]
    public void Needs_a_finished_copy() =>
        Assert.Throws<HeadlessRefusedException>(() => new ClientFolder(Copy(), Guid.NewGuid()).Build());
}
