using System.Text;
using Manager.Core;
using Manager.Core.Forge;
using Manager.Core.Mods;

namespace Manager.Tests;

/// <summary>Fika's two mods come from GitHub, so they work while the Forge is away.</summary>
public sealed class FikaFromGitHubTests : IDisposable
{
    private const string ServerRepo = "project-fika/Fika-Server-CSharp", ClientRepo = "project-fika/Fika-Plugin";

    private readonly string _temp = Directory.CreateTempSubdirectory("fika-github-tests-").FullName;
    private readonly ManagerPaths _paths;
    private readonly FakeGitHub _github;
    private readonly ApiForge _forge;
    private readonly FikaFromGitHub _fika;

    public FikaFromGitHubTests()
    {
        _paths = new ManagerPaths(Path.Combine(_temp, "spt"), Path.Combine(_temp, "data"));
        _github = new FakeGitHub(_paths);
        _forge = new ApiForge(_paths.Downloads) { Down = true };
        _fika = new FikaFromGitHub(_forge, _github, _paths.Downloads);
        _github.Release("SP-Tushonka/build", "5.0.1", ("SPT-5.0.1-48982-e29211c.7z", []));
        _github.Release("SP-Tushonka/build", "5.0.2", ("SPT-5.0.2-50000-aaaaaaa.7z", []));
        _github.Release("SP-Tushonka/build", "5.0.0");
        Fika("3.0.0", "1.3.5.48982");
    }

    public void Dispose() => Directory.Delete(_temp, true);

    private void Fika(string version, string game)
    {
        _github.Notes["v" + version] = $"# Compatible with EFT {game}\n- Something new";
        _github.Release(ServerRepo, "v" + version, ($"Fika.Server.Release.{version}.zip", Encoding.UTF8.GetBytes("server " + version)));
        _github.Release(ClientRepo, "v" + version, ($"Fika.Release.{version}.zip", Encoding.UTF8.GetBytes("client " + version)));
    }

    private async Task<string?> VersionAsync(int mod, string spt, string? version = null) =>
        (await _fika.GetModAsync(mod, spt, version, default)).Version?.Version;

    [Theory]
    [InlineData(FikaMods.Server, "server 3.0.0")]
    [InlineData(FikaMods.Client, "client 3.0.0")]
    public async Task Each_part_is_found_and_downloaded_once(int part, string content)
    {
        var mod = await _fika.GetModAsync(part, "5.0.1", "3.0.0", default);
        var file = await _fika.DownloadAsync(part, mod.Version!, default);

        Assert.Equal(content, File.ReadAllText(file));
        Assert.Equal(_paths.Downloads, Path.GetDirectoryName(file));
        Assert.Empty(Directory.GetFiles(_paths.Uploads));
        _github.DownloadTrouble = "No more.";
        Assert.Equal(file, await _fika.DownloadAsync(part, mod.Version!, default));
    }

    [Fact]
    public async Task The_newest_one_is_of_the_same_game_version_whatever_was_published_last()
    {
        Fika("3.0.1", "1.3.5.48982");
        Fika("4.0.0", "1.4.0.50000");
        Fika("2.4.8", "0.16.9.40743"); // Fika still updates the one for SPT 4.1.

        Assert.Equal("3.0.1", await VersionAsync(FikaMods.Client, "5.0.1"));
        Assert.Equal("4.0.0", await VersionAsync(FikaMods.Client, "5.0.2"));
    }

    [Fact]
    public async Task One_for_another_game_version_does_not_fit()
    {
        Assert.Null(await VersionAsync(FikaMods.Server, "5.0.2"));
        Assert.Null(await VersionAsync(FikaMods.Server, "5.0.2", "3.0.0"));
        Assert.Null(await VersionAsync(FikaMods.Server, "5.0.1", "9.9.9"));
    }

    [Theory]
    [InlineData("5.0.0")] // Its release has no download any more.
    [InlineData("5.0.9")]
    public async Task If_the_game_version_is_not_known_only_a_named_one_is_used(string spt)
    {
        Assert.Equal("3.0.0", await VersionAsync(FikaMods.Server, spt, "3.0.0"));
        Assert.Null(await VersionAsync(FikaMods.Server, spt));
    }

    [Fact]
    public async Task Updates_of_Fika_come_from_GitHub_and_the_others_from_the_Forge()
    {
        _forge.Down = false;
        _forge.Updates[7] = ApiForge.Version(7, "2.0");
        Fika("3.0.1", "1.3.5.48982");

        var report = await _fika.GetUpdatesAsync(
            new Dictionary<int, string> { [FikaMods.Server] = "3.0.0", [FikaMods.Client] = "3.0.1", [7] = "1.0" }, "5.0.1", default);

        Assert.Equal("3.0.1", report.Updates[FikaMods.Server].Version);
        Assert.False(report.Updates.ContainsKey(FikaMods.Client));
        Assert.Equal("2.0", report.Updates[7].Version);
        Assert.Equal([7], _forge.AskedAbout);
    }

    [Fact]
    public async Task Nothing_about_Fika_is_asked_of_the_Forge()
    {
        Assert.Empty(await _fika.GetDependenciesAsync(FikaMods.Server, "3.0.0", "5.0.1", default));
        Assert.Empty(await _fika.GetAcceptedAsync(FikaMods.Client, "3.0.0", default));
        var notes = Assert.Single(await _fika.GetNotesAsync(FikaMods.Client, default));
        Assert.Equal(("3.0.0", true), (notes.Version, notes.IsMarkdown));

        await Assert.ThrowsAsync<ForgeUnavailableException>(() => _fika.GetModAsync(7, "5.0.1", null, default));
    }

    [Fact]
    public void The_page_links_to_GitHub()
    {
        Assert.Equal("https://github.com/" + ServerRepo, ModPage.Of(ManagerApp.Fika(FikaMods.Server, "3.0.0")));
        Assert.Equal("https://github.com/" + ClientRepo, ModPage.Of(ManagerApp.Fika(FikaMods.Client, "3.0.0")));
    }

    [Fact]
    public async Task Trouble_with_GitHub_is_told()
    {
        _github.Down = "GitHub can't be reached.";
        var error = await Assert.ThrowsAsync<ForgeUnavailableException>(() => VersionAsync(FikaMods.Server, "5.0.1", "3.0.0"));
        Assert.Equal("GitHub can't be reached.", error.Message);
    }

    [Fact]
    public async Task Fika_is_planned_while_the_Forge_is_away()
    {
        var plan = await new ModPlanner(_fika, new ModStore(_paths), "5.0.1").FikaAsync("3.0.0", default);
        Assert.Equal(["Project Fika - Server 3.0.0", "Project Fika 3.0.0"], plan.Changes.Select(c => $"{c.Name} {c.Version!.Version}"));
    }

    [Fact]
    public async Task Fikas_updates_need_no_Forge()
    {
        Fika("3.0.1", "1.3.5.48982");

        var report = await _fika.GetUpdatesAsync(new Dictionary<int, string> { [FikaMods.Server] = "3.0.0", [FikaMods.Client] = "3.0.0" }, "5.0.1", default);

        Assert.Equal(["3.0.1", "3.0.1"], report.Updates.Values.Select(v => v.Version));
    }

    [Fact]
    public async Task The_newest_SPT_is_the_highest_one_with_a_download()
    {
        _github.Release("SP-Tushonka/build", "5.0.3");
        _github.Release("SP-Tushonka/build", "5.1.0-BEM", ("SPT-5.1.0-50001-bbbbbbb.7z", []));
        _github.Release("SP-Tushonka/build", "4.1.7", ("SPT-4.1.7-40743-2ef1a5a.7z", []));

        Assert.Equal(new SptRelease("5.0.2", "https://github.com/SP-Tushonka/build/releases/tag/5.0.2"), await _fika.GetNewestSptAsync(default));
    }
}
