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
    private static readonly TestedPair Now = new("5.0.0", "sha256:old", "3.0.0", Files.Of("5.0.0"));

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
        var news = await new PairFinder(new Images(tags.Split('|')), new Files(), new Fikas(fikas, fikas)).FindAsync(Now, default);

        Assert.Equal(next, news.Next is { } pair ? $"{pair.Spt} {pair.Fika}" : null);
        Assert.Equal(waiting, news.Waiting);
        Assert.Equal(big, string.Join('|', news.Big));
        if (news.Next is not { } found) return;
        Assert.Equal(found.Spt == Now.Spt ? "sha256:old" : "sha256:" + found.Spt, found.SptImage);
        Assert.Equal(found.Spt == Now.Spt ? Now.SptFile : Files.Of(found.Spt), found.SptFile);
    }

    [Fact]
    public async Task An_SPT_without_its_download_waits()
    {
        var news = await new PairFinder(new Images("5.0.1"), new Files("5.0.1"), new Fikas("3.0.0 ~5.0.0", "3.0.0 ~5.0.0")).FindAsync(Now, default);
        Assert.Null(news.Next);
        Assert.Equal("SPT 5.0.1 waits for its download.", news.Waiting);
    }

    [Fact]
    public async Task Both_parts_of_Fika_are_needed()
    {
        var forge = new Fikas("3.0.0 5.0.0|3.0.1 5.0.1", "3.0.0 5.0.0");
        Assert.Null((await new PairFinder(new Images("5.0.1"), new Files(), forge).FindAsync(Now, default)).Next);
    }

    [Fact]
    public void All_files_name_the_same_pair_and_version()
    {
        var pair = TestedPair.Current;
        Assert.Contains($"FROM ghcr.io/sp-tushonka/server-csharp:{pair.Spt}@{pair.SptImage} AS spt\n", File.ReadAllText(Path.Combine(Source, "docker/Dockerfile")).ReplaceLineEndings("\n"));
        Assert.Matches("^sha256:[0-9a-f]{64}$", pair.SptImage);
        Assert.StartsWith($"https://github.com/SP-Tushonka/build/releases/download/{pair.Spt}/SPT-{pair.Spt}-", pair.SptFile!.Url);
        Assert.Matches("^[0-9a-f]{64}$", pair.SptFile.Sha256);
        var repository = new Repository(Source);
        Assert.Equal(pair, repository.Pair);
        Assert.Equal(Manager.Web.PanelUpdates.Own.ToString(), repository.Version);
        Assert.NotEqual("", repository.NotesOf(repository.Version).Trim());
        Assert.Contains($"<Version>{repository.Version}</Version>", File.ReadAllText(Path.Combine(Source, "src/SaveOnClose/SaveOnClose.csproj")));
        // The Forge refuses a client plugin with another version than its page.
        Assert.Contains($"<Version>{repository.Version}</Version>", File.ReadAllText(Path.Combine(Source, "src/ServerSettings/Directory.Build.props")));
    }

    [Fact]
    public void Taking_a_pair_changes_every_file()
    {
        foreach (var file in new[] { "versions.json", "CHANGELOG.md", "docker/Dockerfile", "src/Manager.Core/Manager.Core.csproj", "src/Manager.Web/Manager.Web.csproj", "src/SaveOnClose/SaveOnClose.csproj", "src/ServerSettings/Directory.Build.props" })
        {
            Directory.CreateDirectory(Path.GetDirectoryName(Path.Combine(_root, file))!);
            File.Copy(Path.Combine(Source, file), Path.Combine(_root, file));
        }
        var repository = new Repository(_root);
        var before = Version.Parse(repository.Version);
        var next = new TestedPair("5.0.99", "sha256:new", "3.99.0", Files.Of("5.0.99"));

        var version = repository.Take(next);

        Assert.Equal(new Version(before.Major, before.Minor, before.Build + 1).ToString(), version);
        Assert.Equal(next, repository.Pair);
        Assert.Contains("server-csharp:5.0.99@sha256:new AS spt\n", File.ReadAllText(Path.Combine(_root, "docker/Dockerfile")));
        foreach (var name in new[] { "Manager.Core", "Manager.Web", "SaveOnClose" })
            Assert.Contains($"<Version>{version}</Version>", File.ReadAllText(Path.Combine(_root, $"src/{name}/{name}.csproj")));
        Assert.Contains($"<Version>{version}</Version>", File.ReadAllText(Path.Combine(_root, "src/ServerSettings/Directory.Build.props")));
        Assert.Contains("Fika 3.99.0 instead of", repository.NotesOf(version));
        Assert.DoesNotContain("## ", repository.NotesOf(version));
    }

    private sealed class Images(params string[] tags) : ISptImages
    {
        public Task<IReadOnlyList<string>> VersionsAsync(CancellationToken ct) => Task.FromResult<IReadOnlyList<string>>(tags);
        public Task<string> DigestAsync(string version, CancellationToken ct) => Task.FromResult("sha256:" + version);
    }

    private sealed class Files(string? missing = null) : ISptFiles
    {
        public static SptFile Of(string version) => new($"https://example.test/{version}.7z", 1, "abc");

        public Task<SptFile?> FileAsync(string version, CancellationToken ct) => Task.FromResult(version == missing ? null : Of(version));
    }

    /// <summary>Knows Fika's versions as "version constraint", joined by "|".</summary>
    private sealed class Fikas(string server, string client) : IForgeClient
    {
        public Task<IReadOnlyList<ReleaseNotes>> GetNotesAsync(int modId, CancellationToken ct) => throw new NotSupportedException();

        public Task<IReadOnlyDictionary<int, IReadOnlyList<ForgeDependency>>> GetDependenciesAsync(
            IReadOnlyDictionary<int, string> mods, string sptVersion, CancellationToken ct) => throw new NotSupportedException();

        public Task<IReadOnlyDictionary<int, IReadOnlyList<string>>> GetAcceptedAsync(int modId, string version, CancellationToken ct) =>
            throw new NotSupportedException();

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
