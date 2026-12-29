using System.Text.Json;
using System.Text.RegularExpressions;
using Manager.Core.Forge;
using Manager.Core.Mods;
using Manager.Core.Updates;
using Versions;

namespace Manager.Tests;

/// <summary>How the next pair of SPT and Fika is found and put in the files.</summary>
public sealed class PairTests : IDisposable
{
    private static readonly TestedPair Now = new("5.0.0", "sha256:old", "3.0.0");

    private readonly string _root = Directory.CreateTempSubdirectory("pair-tests-").FullName;

    public void Dispose() => Directory.Delete(_root, true);

    private static string Source => Up(AppContext.BaseDirectory);
    private static string Up(string folder) => File.Exists(Path.Combine(folder, "versions.json")) ? folder : Up(Path.GetDirectoryName(folder)!);

    [Theory]
    [InlineData("5.0.0", "3.0.0 ~5.0.0", null, null, "")]
    [InlineData("5.0.1", "3.0.0 ~5.0.0", "5.0.1 3.0.0", null, "")]
    [InlineData("5.0.1", "3.0.0 5.0.0", null, "SPT 5.0.1 waits for a Fika that supports it.", "")]
    [InlineData("5.0.1", "3.0.0 5.0.0|3.0.1 5.0.1", "5.0.1 3.0.1", null, "")]
    [InlineData("5.0.0", "3.0.0 ~5.0.0|3.1.0 ~5.0.0", "5.0.0 3.1.0", null, "")]
    [InlineData("5.0.1|5.0.2", "3.0.0 5.0.0|3.0.1 5.0.1", "5.0.1 3.0.1", "SPT 5.0.2 waits for a Fika that supports it.", "")]
    [InlineData("5.0.2|5.0.10", "3.0.0 ~5.0.0", "5.0.10 3.0.0", null, "")]
    [InlineData("5.1.0|6.0.0", "3.0.0 ~5.0.0", null, null, "SPT 6.0.0")]
    [InlineData("5.0.1|5.1.0", "3.0.0 ~5.0.0", "5.0.1 3.0.0", null, "SPT 5.1.0")]
    [InlineData("5.0.1", "3.0.0 ~5.0.0|4.0.0 ~5.0.0", "5.0.1 3.0.0", null, "Fika 4.0.0")]
    [InlineData("4.1.9|5.0|latest|5.0.1-BEM-20261222", "3.0.0 ~5.0.0|2.9.0 *", null, null, "")]
    [InlineData("5.0.1", "2.9.0 *", null, "SPT 5.0.1 waits for a Fika that supports it.", "")]
    public async Task The_next_pair_is_a_small_step_with_a_Fika_that_fits(string tags, string fikas, string? next, string? waiting, string big)
    {
        var news = await new PairFinder(new Images(tags.Split('|')), new Fikas(fikas, fikas)).FindAsync(Now, default);

        Assert.Equal(next, news.Next is { } pair ? $"{pair.Spt} {pair.Fika}" : null);
        Assert.Equal(waiting, news.Waiting);
        Assert.Equal(big, string.Join('|', news.Big));
        if (news.Next is { } found) Assert.Equal(found.Spt == Now.Spt ? "sha256:old" : "sha256:" + found.Spt, found.SptImage);
    }

    [Fact]
    public async Task Both_parts_of_Fika_are_needed()
    {
        var forge = new Fikas("3.0.0 5.0.0|3.0.1 5.0.1", "3.0.0 5.0.0");
        Assert.Null((await new PairFinder(new Images("5.0.1"), forge).FindAsync(Now, default)).Next);
    }

    [Fact]
    public void All_files_name_the_same_pair_and_version()
    {
        var pair = TestedPair.Current;
        Assert.Contains($"FROM ghcr.io/sp-tushonka/server-csharp:{pair.Spt}@{pair.SptImage} AS spt\n", File.ReadAllText(Path.Combine(Source, "docker/Dockerfile")).ReplaceLineEndings("\n"));
        Assert.Matches("^sha256:[0-9a-f]{64}$", pair.SptImage);
        var repository = new Repository(Source);
        Assert.Equal(pair, repository.Pair);
        Assert.Equal(Manager.Web.PanelUpdates.Own.ToString(), repository.Version);
        Assert.NotEqual("", repository.NotesOf(repository.Version).Trim());
    }

    [Fact]
    public void Taking_a_pair_changes_every_file()
    {
        foreach (var file in new[] { "versions.json", "CHANGELOG.md", "docker/Dockerfile", "src/Manager.Core/Manager.Core.csproj", "src/Manager.Web/Manager.Web.csproj" })
        {
            Directory.CreateDirectory(Path.GetDirectoryName(Path.Combine(_root, file))!);
            File.Copy(Path.Combine(Source, file), Path.Combine(_root, file));
        }
        var repository = new Repository(_root);
        var before = Version.Parse(repository.Version);
        var next = new TestedPair("5.0.99", "sha256:new", "3.99.0");

        var version = repository.Take(next);

        Assert.Equal(new Version(before.Major, before.Minor, before.Build + 1).ToString(), version);
        Assert.Equal(next, repository.Pair);
        Assert.Contains("server-csharp:5.0.99@sha256:new AS spt\n", File.ReadAllText(Path.Combine(_root, "docker/Dockerfile")));
        foreach (var name in new[] { "Core", "Web" })
            Assert.Contains($"<Version>{version}</Version>", File.ReadAllText(Path.Combine(_root, $"src/Manager.{name}/Manager.{name}.csproj")));
        Assert.Contains("Fika 3.99.0 instead of", repository.NotesOf(version));
        Assert.DoesNotContain("## ", repository.NotesOf(version));
    }

    private sealed class Images(params string[] tags) : ISptImages
    {
        public Task<IReadOnlyList<string>> VersionsAsync(CancellationToken ct) => Task.FromResult<IReadOnlyList<string>>(tags);
        public Task<string> DigestAsync(string version, CancellationToken ct) => Task.FromResult("sha256:" + version);
    }

    /// <summary>Knows Fika's versions as "version constraint", joined by "|".</summary>
    private sealed class Fikas(string server, string client) : IForgeClient
    {
        public Task<ForgeMod> GetModAsync(int modId, string sptVersion, string? version, CancellationToken ct)
        {
            var found = (modId == FikaMods.Server ? server : client).Split('|').Select(v => v.Split(' ', 2))
                .Where(v => SptConstraint.Accepts(v[1], sptVersion) && (version is null || v[0] == version))
                .Select(v => v[0]).OrderByDescending(v => v, ModVersionOrder.Instance).FirstOrDefault();
            return Task.FromResult(new ForgeMod(modId, "", "", "", "", found is null ? null : new ForgeVersion(1, found, "", null, "")));
        }

        public Task<IReadOnlyList<ForgeMod>> SearchAsync(string text, string sptVersion, CancellationToken ct) => throw new NotSupportedException();
        public Task<IReadOnlyList<string>> GetFilesAsync(int modId, int versionId, CancellationToken ct) => throw new NotSupportedException();
        public Task<IReadOnlyList<ForgeDependency>> GetDependenciesAsync(int modId, string version, string sptVersion, CancellationToken ct) => throw new NotSupportedException();
        public Task<SptRelease?> GetNewestSptAsync(CancellationToken ct) => throw new NotSupportedException();
        public void Refresh() => throw new NotSupportedException();
        public Task<UpdateReport> GetUpdatesAsync(IReadOnlyDictionary<int, string> installed, string sptVersion, CancellationToken ct) => throw new NotSupportedException();
        public Task<string> DownloadAsync(int modId, ForgeVersion version, CancellationToken ct) => throw new NotSupportedException();
    }
}
