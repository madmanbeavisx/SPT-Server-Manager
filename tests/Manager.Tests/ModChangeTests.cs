using System.IO.Compression;
using Manager.Core;
using Manager.Core.Archives;
using Manager.Core.Forge;
using Manager.Core.Mods;
using Manager.Core.Server;

namespace Manager.Tests;

/// <summary>Planning is tested here, applying in ModChangeTests.Applying.cs.</summary>
public sealed partial class ModChangeTests : IDisposable
{
    private const string Spt = "5.0.0";
    private const int FikaServer = 2357, FikaClient = 2326;

    private readonly string _temp = Directory.CreateTempSubdirectory("modchange-tests-").FullName;
    private readonly CancellationToken _ct = CancellationToken.None;
    private readonly ManagerPaths _paths;
    private readonly ModStore _store;
    private readonly FakeForge _forge;
    private readonly ModPlanner _planner;

    public ModChangeTests()
    {
        _paths = new ManagerPaths(Path.Combine(_temp, "spt"), Path.Combine(_temp, "data"));
        _store = new ModStore(_paths);
        _forge = new FakeForge(_paths.Downloads);
        _planner = new ModPlanner(_forge, _store, Spt);
        Directory.CreateDirectory(_paths.UserMods);
        SetUpApplying();
    }

    public void Dispose() => Directory.Delete(_temp, true);

    private static InstalledMod Installed(int id, string name, string version = "1.0.0", params int[] dependsOn) =>
        new(id, "guid." + id, name, version, id * 10, FikaMods.Contains(id), dependsOn, [], []);

    private static ForgeDependency Needs(int id, string name, string? version = "1.0.0", params ForgeDependency[] children) =>
        new(id, name, version is null ? null : FakeForge.Version(id, version), false, children);

    private static async Task<string> Refusal(Task<ChangePlan> plan) =>
        (await Assert.ThrowsAsync<ModRefusedException>(() => plan)).Message;

    private static string[] Lines(ChangePlan plan) =>
        plan.Changes.Select(c => $"{c.Kind} {c.Name} {c.Version?.Version}".TrimEnd()).ToArray();

    // ---- Install ----

    [Fact]
    public async Task Install_includes_missing_dependencies_first()
    {
        _store.Save([Installed(4, "Present")]);
        _forge.Mod(1, "Main", "2.0.0").Mod(2, "Library").Mod(3, "Core").Mod(4, "Present");
        _forge.Dependencies[1] = [Needs(2, "Library", "1.0.0", Needs(3, "Core")), Needs(4, "Present"), Needs(3, "Core")];

        var plan = await _planner.InstallAsync(1, _ct);

        Assert.Equal(["Install Core 1.0.0", "Install Library 1.0.0", "Install Main 2.0.0"], Lines(plan));
        Assert.Equal(["guid.3", "guid.2", "guid.1"], plan.Changes.Select(c => c.Guid));
        Assert.Equal([[], [3], [2, 4, 3]], plan.Changes.Select(c => c.DependsOn.ToArray()));
        Assert.Empty(plan.Warnings);
        Assert.NotEqual(Guid.Empty, plan.Id);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Conflict_or_missing_version_is_refused(bool conflict)
    {
        _forge.Mod(1, "Main").Mod(2, "Library");
        _forge.Dependencies[1] = [conflict ? Needs(2, "Library") with { Conflict = true } : Needs(2, "Library", null)];

        var message = await Refusal(_planner.InstallAsync(1, _ct));

        Assert.Contains("Main", message);
        Assert.Contains("Library", message);
    }

    [Fact]
    public async Task Nested_missing_version_names_the_mod_that_needs_it()
    {
        _forge.Mod(1, "Main").Mod(2, "Library");
        _forge.Dependencies[1] = [Needs(2, "Library", "1.0.0", Needs(3, "Core", null))];

        Assert.Equal("Library needs Core, which has no version for SPT 5.0.0.", await Refusal(_planner.InstallAsync(1, _ct)));
    }

    [Theory]
    [InlineData("compatible", false)]
    [InlineData("unknown", true)]
    [InlineData("incompatible", true)]
    public async Task Unknown_or_bad_Fika_compatibility_warns(string compatibility, bool warns)
    {
        _forge.Mod(1, "Main").Mod(2, "Library", "1.0.0", compatibility);
        _forge.Dependencies[1] = [Needs(2, "Library") with { Version = FakeForge.Version(2, "1.0.0", compatibility) }];

        var plan = await _planner.InstallAsync(1, _ct);

        Assert.Equal(warns ? 1 : 0, plan.Warnings.Count);
        Assert.All(plan.Warnings, w => Assert.Contains("Library", w));
    }

    [Fact]
    public async Task Install_without_a_fitting_version_is_refused()
    {
        _forge.Mod(1, "Main", null);

        Assert.Equal("Main has no version for SPT 5.0.0.", await Refusal(_planner.InstallAsync(1, _ct)));
    }

    [Fact]
    public async Task Install_of_an_installed_mod_is_refused()
    {
        _store.Save([Installed(1, "Main")]);
        _forge.Mod(1, "Main", "2.0.0");

        Assert.Equal("Main is already installed.", await Refusal(_planner.InstallAsync(1, _ct)));
    }

    [Fact]
    public async Task Older_dependency_is_updated_and_newer_one_is_left_alone()
    {
        _store.Save([Installed(2, "Old", "1.0.0"), Installed(3, "New", "3.0.0")]);
        _forge.Mod(1, "Main");
        _forge.Dependencies[1] = [Needs(2, "Old", "1.10.0"), Needs(3, "New", "2.0.0")];

        var plan = await _planner.InstallAsync(1, _ct);

        Assert.Equal(["Update Old 1.10.0", "Install Main 1.0.0"], Lines(plan));
        Assert.Equal(2, plan.Warnings.Count);
        Assert.Contains("Old", plan.Warnings[0]);
        Assert.Contains("New", plan.Warnings[1]);
    }

    [Theory]
    [InlineData("3.1.0")]
    [InlineData("2.0.0")]
    public async Task Fika_as_a_dependency_is_never_changed(string asked)
    {
        _store.Save([Installed(FikaServer, "Fika Server", "3.0.0"), Installed(FikaClient, "Fika Client", "3.0.0")]);
        _forge.Mod(1, "Main");
        _forge.Dependencies[1] = [Needs(FikaServer, "Fika Server", asked)];

        var plan = await _planner.InstallAsync(1, _ct);

        Assert.Equal(["Install Main 1.0.0"], Lines(plan));
        Assert.Equal([FikaServer], plan.Changes[0].DependsOn);
        Assert.Contains("Fika Server", Assert.Single(plan.Warnings));
    }

    [Fact]
    public async Task Mod_that_needs_Fika_is_refused_while_Fika_is_missing()
    {
        _forge.Mod(1, "Main");
        _forge.Dependencies[1] = [Needs(FikaClient, "Fika Client", "3.0.0")];

        Assert.Contains("Fika Client", await Refusal(_planner.InstallAsync(1, _ct)));
    }

    [Fact]
    public async Task Mods_that_need_each_other_do_not_loop()
    {
        _forge.Mod(1, "One").Mod(2, "Two");
        var children = new List<ForgeDependency>();
        var two = new ForgeDependency(2, "Two", FakeForge.Version(2, "1.0.0"), false, children);
        children.Add(new ForgeDependency(1, "One", FakeForge.Version(1, "1.0.0"), false, [two]));
        _forge.Dependencies[1] = [two];

        var plan = await _planner.InstallAsync(1, _ct).WaitAsync(TimeSpan.FromSeconds(10));

        Assert.Equal(["Install Two 1.0.0", "Install One 1.0.0"], Lines(plan));
        Assert.Equal([1], plan.Changes[0].DependsOn);

        _store.Save([Installed(1, "One", "1.0.0", 2), Installed(2, "Two", "1.0.0", 1)]);
        Assert.Contains("Two", await Refusal(_planner.RemoveAsync(1, _ct)));
    }

    // ---- Remove ----

    [Fact]
    public async Task Remove_is_refused_while_needed()
    {
        _store.Save([Installed(1, "Main", "1.0.0", 2), Installed(2, "Library")]);

        Assert.Equal("Library is needed by Main. To remove them together, add that removal to the queue first.", await Refusal(_planner.RemoveAsync(2, _ct)));

        var plan = await _planner.RemoveAsync(1, _ct);
        Assert.Equal(["Remove Main"], Lines(plan));
        Assert.Equal("Mod 9 is not installed.", await Refusal(_planner.RemoveAsync(9, _ct)));
    }

    [Theory]
    [InlineData(FikaServer)]
    [InlineData(FikaClient)]
    public async Task Fika_cannot_be_removed(int id)
    {
        _store.Save([Installed(FikaServer, "Fika Server"), Installed(FikaClient, "Fika Client")]);

        Assert.Equal("Fika cannot be removed.", await Refusal(_planner.RemoveAsync(id, _ct)));
    }

    // ---- Fika ----

    [Theory]
    [InlineData(FikaServer)]
    [InlineData(FikaClient)]
    public async Task Fika_parts_change_together(int asked)
    {
        _store.Save([Installed(FikaServer, "Fika Server", "3.0.0"), Installed(FikaClient, "Fika Client", "3.0.0")]);
        _forge.Update(FikaServer, "3.1.0").Update(FikaClient, "3.1.0");

        Assert.Equal(["Update Fika Server 3.1.0", "Update Fika Client 3.1.0"], Lines(await _planner.UpdateAsync([asked], _ct)));

        _forge.Update(FikaClient, "3.0.5");
        Assert.Contains("Fika", await Refusal(_planner.UpdateAsync([asked], _ct)));

        _forge.Updates.Remove(FikaClient);
        Assert.Contains("Fika", await Refusal(_planner.UpdateAsync([asked], _ct)));
    }

    [Fact]
    public async Task Fika_is_installed_as_a_pair()
    {
        _forge.Mod(FikaServer, "Fika Server", "3.0.0", "unknown").Mod(FikaClient, "Fika Client", "3.0.0", "unknown");
        // A pick of the Forge that differs from the asked version must not get in the way.
        _forge.Dependencies[FikaServer] = [Needs(FikaClient, "Fika Client", "3.0.9")];

        var plan = await _planner.FikaAsync("3.0.0", _ct);

        Assert.Equal(["Install Fika Server 3.0.0", "Install Fika Client 3.0.0"], Lines(plan));
        Assert.Empty(plan.Warnings);
        Assert.Contains("client", await Refusal(WithoutClient()));

        Task<ChangePlan> WithoutClient()
        {
            _forge.Mod(FikaClient, "Fika Client", "2.9.0");
            return _planner.FikaAsync("3.0.0", _ct);
        }
    }

    [Fact]
    public async Task Fika_that_is_there_already_is_refused_and_a_missing_half_is_added()
    {
        _forge.Mod(FikaServer, "Fika Server", "3.0.0").Mod(FikaClient, "Fika Client", "3.0.0");
        _store.Save([Installed(FikaServer, "Fika Server", "3.0.0")]);
        Assert.Equal(["Install Fika Client 3.0.0"], Lines(await _planner.FikaAsync("3.0.0", _ct)));

        _store.Save([Installed(FikaServer, "Fika Server", "3.0.0"), Installed(FikaClient, "Fika Client", "3.0.0")]);
        Assert.Equal("Fika 3.0.0 is already installed.", await Refusal(_planner.FikaAsync("3.0.0", _ct)));

        // Another way to write the same version.
        _store.Save([Installed(FikaServer, "Fika Server", "3.0.0"), Installed(FikaClient, "Fika Client", "v3.0.0")]);
        Assert.Equal("Fika 3.0.0 is already installed.", await Refusal(_planner.FikaAsync("3.0.0", _ct)));
    }

    [Theory]
    [InlineData(FikaServer)]
    [InlineData(FikaClient)]
    public async Task Fika_part_cannot_be_installed_alone(int id)
    {
        _forge.Mod(id, "Fika part");

        Assert.Contains("Fika", await Refusal(_planner.InstallAsync(id, _ct)));
    }

    // ---- Update ----

    [Fact]
    public async Task Update_takes_the_Forges_versions_and_leaves_blocked_mods_out()
    {
        _store.Save([Installed(1, "One"), Installed(2, "Two"), Installed(3, "Three"), Installed(4, "Four"), Installed(5, "Five")]);
        _forge.Mod(1, "One", "9.0.0").Mod(6, "Six");
        _forge.Update(1, "1.1.0").Update(5, "1.1.0");
        _forge.Blocked[2] = "One needs version ^1.0.0.";
        _forge.Incompatible.Add(3);
        _forge.Dependencies[1] = [Needs(6, "Six")];
        _forge.Dependencies[5] = [Needs(7, "Seven", null)];

        var plan = await _planner.UpdateAsync([1, 2, 3, 4, 5, 1], _ct);

        Assert.Equal(["Install Six 1.0.0", "Update One 1.1.0"], Lines(plan));
        Assert.Equal([6], plan.Changes[1].DependsOn);
        Assert.Equal(4, plan.Warnings.Count);
        Assert.Contains(plan.Warnings, w => w.Contains("Two") && w.Contains("One needs version ^1.0.0."));
        Assert.Contains(plan.Warnings, w => w.Contains("Three"));
        Assert.Contains(plan.Warnings, w => w.Contains("Four") && w.Contains("up to date"));
        Assert.Contains(plan.Warnings, w => w.Contains("Five") && w.Contains("Seven"));
        Assert.Equal([1, 2, 3, 4, 5], _forge.AskedForUpdates.Order());
    }

    [Fact]
    public async Task Update_with_nothing_left_or_not_installed_is_refused()
    {
        _store.Save([Installed(2, "Two")]);
        _forge.Blocked[2] = "One needs version ^1.0.0.";

        Assert.Contains("One needs version ^1.0.0.", await Refusal(_planner.UpdateAsync([2], _ct)));
        Assert.Equal("Mod 9 is not installed.", await Refusal(_planner.UpdateAsync([2, 9], _ct)));
        Assert.Equal("There is nothing to update.", await Refusal(_planner.UpdateAsync([], _ct)));
    }

    [Fact]
    public async Task Updated_dependency_comes_before_the_mod_that_needs_it()
    {
        _store.Save([Installed(1, "Main", "1.0.0", 2), Installed(2, "Library")]);
        _forge.Update(1, "2.0.0").Update(2, "2.0.0");
        _forge.Dependencies[1] = [Needs(2, "Library", "2.0.0")];

        Assert.Equal(["Update Library 2.0.0", "Update Main 2.0.0"], Lines(await _planner.UpdateAsync([1, 2], _ct)));
    }

    [Fact]
    public async Task Update_that_needs_another_version_than_the_plan_has_is_left_out()
    {
        _store.Save([Installed(1, "One"), Installed(2, "Two"), Installed(3, "Library")]);
        _forge.Update(1, "2.0.0").Update(2, "2.0.0");
        _forge.Dependencies[1] = [Needs(3, "Library", "1.5.0")];
        _forge.Dependencies[2] = [Needs(3, "Library", "2.0.0")];

        var plan = await _planner.UpdateAsync([1, 2], _ct);

        Assert.Equal(["Update Library 1.5.0", "Update One 2.0.0"], Lines(plan));
        Assert.Contains(plan.Warnings, w => w.StartsWith("Two is not updated") && w.Contains("Library"));
    }

    // ---- Fakes ----

    private sealed class FakeForge(string downloads) : IForgeClient
    {
        public Task<IReadOnlyList<ReleaseNotes>> GetNotesAsync(int modId, CancellationToken ct) => throw new NotSupportedException();

        public Task<IReadOnlyDictionary<int, IReadOnlyList<ForgeDependency>>> GetDependenciesAsync(
            IReadOnlyDictionary<int, string> mods, string sptVersion, CancellationToken ct) => throw new NotSupportedException();

        public Task<IReadOnlyDictionary<int, IReadOnlyList<string>>> GetAcceptedAsync(int modId, string version, CancellationToken ct) =>
            throw new NotSupportedException();

        private readonly Dictionary<int, ForgeMod> _mods = [];

        public Dictionary<int, List<ForgeDependency>> Dependencies { get; } = [];
        public Dictionary<int, ForgeVersion> Updates { get; } = [];
        public Dictionary<int, string> Blocked { get; } = [];
        public HashSet<int> Incompatible { get; } = [];
        public int[] AskedForUpdates { get; private set; } = [];

        /// <summary>What each mod's download holds, by mod ID and version. Null is a file that is no archive.</summary>
        public Dictionary<(int, string), (string Name, string Content)[]?> Archives { get; } = [];
        public List<string> Fetched { get; } = [];
        public Action<int>? OnDownload { get; set; }

        public static ForgeVersion Version(int id, string version, string compatibility = "compatible") =>
            new(id * 1000 + version.Sum(c => c), version, "https://example.test/" + id, null, compatibility);

        public FakeForge Mod(int id, string name, string? version = "1.0.0", string compatibility = "compatible")
        {
            _mods[id] = new ForgeMod(id, "guid." + id, name, "", "", version is null ? null : Version(id, version, compatibility));
            return this;
        }

        public FakeForge Update(int id, string version)
        {
            Updates[id] = Version(id, version);
            return this;
        }

        public Task<IReadOnlyList<ForgeMod>> SearchAsync(string text, string sptVersion, CancellationToken ct) =>
            throw new NotSupportedException();

        public Task<ForgeMod> GetModAsync(int modId, string sptVersion, string? version, CancellationToken ct)
        {
            Assert.Equal(Spt, sptVersion);
            var mod = _mods.GetValueOrDefault(modId) ?? new ForgeMod(modId, "guid." + modId, "Mod " + modId, "", "", null);
            return Task.FromResult(version is null || mod.Version?.Version == version ? mod : mod with { Version = null });
        }

        public Task<IReadOnlyList<string>> GetFilesAsync(int modId, int versionId, CancellationToken ct) =>
            throw new NotSupportedException();

        public Task<IReadOnlyList<ForgeDependency>> GetDependenciesAsync(int modId, string version, string sptVersion, CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<ForgeDependency>>(Dependencies.GetValueOrDefault(modId) ?? []);

        public Task<SptRelease?> GetNewestSptAsync(CancellationToken ct) => throw new NotSupportedException();
        public void Refresh() => throw new NotSupportedException();

        public Task<UpdateReport> GetUpdatesAsync(IReadOnlyDictionary<int, string> installed, string sptVersion, CancellationToken ct)
        {
            AskedForUpdates = installed.Keys.ToArray();
            return Task.FromResult(new UpdateReport(Updates, Blocked, Incompatible));
        }

        public Task<string> DownloadAsync(int modId, ForgeVersion version, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            OnDownload?.Invoke(modId);
            Directory.CreateDirectory(downloads);
            var file = Path.Combine(downloads, $"{modId}-{version.Id}");
            if (File.Exists(file)) return Task.FromResult(file);

            Fetched.Add($"{modId} {version.Version}");
            if (Archives[(modId, version.Version)] is not { } entries)
            {
                File.WriteAllText(file, "<html>not an archive</html>");
                return Task.FromResult(file);
            }
            using var zip = ZipFile.Open(file, ZipArchiveMode.Create);
            foreach (var (name, content) in entries)
            {
                using var writer = new StreamWriter(zip.CreateEntry(name).Open());
                writer.Write(content);
            }
            return Task.FromResult(file);
        }
    }
}
