using System.Net;
using Manager.Core.Updates;

namespace Manager.Tests;

public sealed partial class ApiTests
{
    private sealed class FakeReleases(Release? newest) : IReleases
    {
        public int Asked;

        public Task<Release?> NewestAsync(CancellationToken ct)
        {
            Interlocked.Increment(ref Asked);
            return Task.FromResult(newest);
        }
    }

    private async Task<(ManagerApp App, UpdaterMailbox Updater, FakeReleases Releases)> AppWithUpdaterAsync(string newest = "99.0.0")
    {
        var folder = Path.Combine(_temp, "updater");
        Directory.CreateDirectory(Path.Combine(folder, "in"));
        var releases = new FakeReleases(new Release(Version.Parse(newest), "https://github.com/new"));
        var time = new FakeTime();
        var app = new ManagerApp(_temp) { Time = time, Releases = releases, UpdaterDir = folder };
        _apps.Add(app);
        await app.WithFika().SignedInAsync();
        return (app, new UpdaterMailbox(folder, time), releases);
    }

    [Fact]
    public async Task Usage_and_panel_need_the_password()
    {
        var app = App().WithFika();
        Assert.Equal(HttpStatusCode.Unauthorized, (await app.GetAsync("usage")).Code);
        Assert.Equal(HttpStatusCode.Unauthorized, (await app.GetAsync("panel")).Code);
        Assert.Equal(HttpStatusCode.Unauthorized, (await app.PostAsync("panel/update")).Code);
        await app.SignedInAsync();
        Assert.True((await app.GetAsync("usage")).Json.GetProperty("diskTotal").GetInt64() > 0);
    }

    private sealed class SomePlayers : Manager.Core.Server.IOnlinePlayers
    {
        public Task<IReadOnlyList<Manager.Core.Server.OnlinePlayer>?> ReadAsync(CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<Manager.Core.Server.OnlinePlayer>?>([new("Zoe", 12, "Woods")]);
    }

    [Fact]
    public async Task Players_need_the_password()
    {
        var app = new ManagerApp(_temp) { Players = new SomePlayers() };
        _apps.Add(app);
        app.WithFika();
        Assert.Equal(HttpStatusCode.Unauthorized, (await app.GetAsync("players")).Code);
        await app.SignedInAsync();
        Assert.Equal("""{"players":[{"name":"Zoe","level":12,"place":"Woods"}]}""", (await app.GetAsync("players")).Json.GetRawText());
    }

    [Fact]
    public async Task A_new_version_is_shown_and_the_button_only_with_an_updater()
    {
        var (app, updater, releases) = await AppWithUpdaterAsync();
        var news = (await app.GetAsync("panel")).Json;
        Assert.Equal("99.0.0", Text(news, "newest"));
        Assert.False(news.GetProperty("canUpdate").GetBoolean());
        Assert.Equal(HttpStatusCode.Conflict, (await app.PostAsync("panel/update")).Code);

        updater.Write(new UpdaterState(1, false, null, "Docker says: no", default));
        news = (await app.GetAsync("panel")).Json;
        Assert.True(news.GetProperty("canUpdate").GetBoolean());
        Assert.Equal("Docker says: no", Text(news, "error"));
        Assert.Equal(1, releases.Asked);

        app.Time.Advance(TimeSpan.FromMinutes(1)); // It has stopped since.
        Assert.False((await app.GetAsync("panel")).Json.GetProperty("canUpdate").GetBoolean());
    }

    [Fact]
    public async Task An_old_version_is_no_news()
    {
        var (app, _, _) = await AppWithUpdaterAsync("1.0.0");
        Assert.Equal(System.Text.Json.JsonValueKind.Null, (await app.GetAsync("panel")).Json.GetProperty("newest").ValueKind);
    }

    [Fact]
    public async Task An_update_blocks_changes_until_the_updater_is_done()
    {
        var (app, updater, _) = await AppWithUpdaterAsync();
        updater.Write(new UpdaterState(1, false, null, null, default));
        Assert.Equal(HttpStatusCode.Accepted, (await app.PostAsync("panel/update")).Code);
        await app.Time.TimerStarted(TimeSpan.FromSeconds(1));
        Assert.True(updater.Take());

        updater.Write(new UpdaterState(2, true, "Downloading the new version", null, default));
        app.Time.Advance(TimeSpan.FromSeconds(1));
        await app.Time.TimerStarted(TimeSpan.FromSeconds(1));
        var status = await app.StatusAsync();
        Assert.True(status.GetProperty("busy").GetBoolean());
        Assert.Equal("Downloading the new version", Text(status, "step"));
        Assert.Contains("panel is being updated", (await app.PostAsync("server/stop")).Message);

        updater.Write(new UpdaterState(2, false, null, "Docker says: no", default));
        app.Time.Advance(TimeSpan.FromSeconds(1));
        await app.IdleAsync();
        Assert.Equal("Docker says: no", Text((await app.GetAsync("panel")).Json, "error"));
    }

    [Fact]
    public async Task An_updater_that_does_not_answer_is_not_waited_for()
    {
        var (app, updater, _) = await AppWithUpdaterAsync();
        updater.Write(new UpdaterState(1, false, null, null, default));
        await app.PostAsync("panel/update");
        await app.Time.TimerStarted(TimeSpan.FromSeconds(1));
        app.Time.Advance(TimeSpan.FromSeconds(31));
        await app.IdleAsync();
        Assert.Contains("does not answer", Text(await app.StatusAsync(), "lastError"));
        Assert.False(updater.Take());
    }
}
