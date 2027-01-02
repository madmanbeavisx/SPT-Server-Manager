using System.Net;
using System.Text.Json;
using Manager.Core.Forge;
using Manager.Core.Mods;
using Manager.Core.Server;
using Manager.Core.Updates;

namespace Manager.Tests;

/// <summary>Matching Fika at the start, the first start with a new SPT, and the versions the page shows.</summary>
public sealed partial class ApiTests
{
    private string LastSpt => Path.Combine(_temp, "data", "last-spt.txt");

    private ManagerApp AppWithFika(string installed, string onForge = "3.0.0", string? pin = null, string? lastSpt = null, Release? release = null)
    {
        var app = new ManagerApp(_temp)
        {
            Time = new FakeTime(), FikaPin = pin, Releases = release is null ? new NoReleases() : new FakeReleases(release),
        };
        _apps.Add(app);
        app.Forge.WithFika(onForge);
        Directory.CreateDirectory(app.Paths.DataDir);
        app.Store.Save([ManagerApp.Fika(FikaServer, installed), ManagerApp.Fika(FikaClient, installed)]);
        if (lastSpt is not null) File.WriteAllText(LastSpt, lastSpt);
        return app;
    }

    private static async Task<HttpStatusCode> HealthAsync(ManagerApp app) =>
        (await app.SendAsync(new HttpRequestMessage(HttpMethod.Get, "/healthz"))).Code;

    [Theory]
    [InlineData("2.4.0", null, "3.0.0")]  // Older than the pair.
    [InlineData("3.1.0", null, "3.1.0")]  // The user took a newer one.
    [InlineData("2.4.0", "2.4.0", "2.4.0")] // Held.
    [InlineData("3.1.0", "3.0.0", "3.1.0")] // Never down.
    public async Task Fika_is_brought_up_to_its_version_before_SPT_starts(string installed, string? pin, string expected)
    {
        var app = await AppWithFika(installed, pin: pin).SignedInAsync();

        var status = await app.StatusAsync();
        Assert.Equal((expected, "running"), (Text(status, "fikaVersion"), Text(status, "state")));
        Assert.Equal(JsonValueKind.Null, status.GetProperty("lastError").ValueKind);
        Assert.Single(app.Spt.Calls, "start");
    }

    [Fact]
    public async Task Without_the_Forge_SPT_starts_with_the_old_Fika()
    {
        var app = AppWithFika("2.4.0");
        app.Forge.Down = true;
        await app.SignedInAsync();

        var status = await app.StatusAsync();
        Assert.Equal(("2.4.0", "running"), (Text(status, "fikaVersion"), Text(status, "state")));
        Assert.StartsWith("Fika could not be updated to 3.0.0, so SPT is started with Fika 2.4.0.", Text(status, "lastError"));
    }

    [Fact]
    public async Task A_Fika_with_which_SPT_loads_no_mods_is_undone()
    {
        var app = AppWithFika("2.4.0");
        app.Spt.OnStart = spt => spt.ModsRejected = app.Store.Load()[0].Version == "3.0.0";
        await app.SignedInAsync();

        var status = await app.StatusAsync();
        Assert.Equal(("2.4.0", "running"), (Text(status, "fikaVersion"), Text(status, "state")));
        Assert.Contains("previous mods are back", Text(status, "lastError"));
    }

    [Theory]
    [InlineData("4.9.9", true)]
    [InlineData("5.0.0", false)]
    [InlineData(null, false)] // Written by no version before 1.4, which all had SPT 5.0.0.
    public async Task The_first_start_with_a_new_SPT_makes_a_backup(string? last, bool backup)
    {
        var app = await AppWithFika("3.0.0", lastSpt: last).SignedInAsync();

        Assert.Equal(HttpStatusCode.OK, await HealthAsync(app));
        Assert.Equal(backup, Directory.Exists(app.Paths.Backups) && Directory.GetDirectories(app.Paths.Backups).Length > 0);
        Assert.Equal("5.0.0", File.ReadAllText(LastSpt));
    }

    [Theory]
    [InlineData("4.9.9", HttpStatusCode.ServiceUnavailable)]
    [InlineData("5.0.0", HttpStatusCode.OK)] // Only a new SPT is to blame.
    public async Task A_new_SPT_that_loads_no_mods_is_unhealthy_until_that_is_put_right(string last, HttpStatusCode expected)
    {
        var app = AppWithFika("3.0.0", lastSpt: last);
        app.Spt.ModsRejected = true;
        await app.SignedInAsync();

        Assert.Equal(expected, await HealthAsync(app));
        Assert.Equal(last, File.ReadAllText(LastSpt));
        if (expected == HttpStatusCode.OK) return;
        Assert.StartsWith("SPT 5.0.0 does not run properly with these mods.", Text(await app.StatusAsync(), "lastError"));
        app.Spt.ModsRejected = false;
        Assert.Equal(HttpStatusCode.OK, await HealthAsync(app));
    }

    [Fact]
    public async Task While_a_new_SPT_is_tried_the_container_is_not_healthy_yet()
    {
        var app = AppWithFika("2.4.0", lastSpt: "4.9.9");
        var go = new TaskCompletionSource();
        app.Forge.OnDownload = _ => go.Task;
        await app.SignedInAsync(settled: false);

        Assert.Equal(HttpStatusCode.ServiceUnavailable, await HealthAsync(app));
        go.SetResult();
        await app.IdleAsync();
        Assert.Equal(HttpStatusCode.OK, await HealthAsync(app));
    }

    [Fact]
    public async Task An_untested_Fika_is_marked_and_a_held_one_is_not_offered()
    {
        var app = AppWithFika("3.0.0");
        foreach (var id in new[] { FikaServer, FikaClient }) app.Forge.Updates[id] = ApiForge.Version(id, "3.1.0");
        await app.SignedInAsync();
        var row = (await app.GetAsync("mods")).Json.GetProperty("mods")[0];
        Assert.Equal("3.1.0", Text(row, "update"));
        Assert.True(row.GetProperty("untested").GetBoolean());

        await app.DisposeAsync();
        var held = AppWithFika("3.0.0", pin: "3.0.0");
        foreach (var id in new[] { FikaServer, FikaClient }) held.Forge.Updates[id] = ApiForge.Version(id, "3.1.0");
        await held.SignedInAsync();
        row = (await held.GetAsync("mods")).Json.GetProperty("mods")[0];
        Assert.Equal(JsonValueKind.Null, row.GetProperty("update").ValueKind);
        Assert.Contains("holds Fika at 3.0.0", Text(row, "note"));
        var refused = await held.PostAsync("plan", new { kind = "update", modIds = new[] { FikaServer, FikaClient } });
        Assert.Contains("held at 3.0.0", refused.Message);
    }

    [Fact]
    public async Task The_versions_tell_what_an_update_means_for_the_mods()
    {
        var next = new Release(new Version(99, 0, 0), "https://github.com/new", new TestedPair("5.0.7", "sha256:x", "3.0.0"));
        var app = AppWithFika("3.0.0", pin: "3.0.0", release: next);
        app.Store.Save([.. app.Store.Load(), Installed(1, "Old"), Installed(2, "Behind"), Installed(3, "Fine"), Installed(-4, "Mine")]);
        app.Forge.Mod(2, "Behind", "2.0.0", "compatible").Mod(3, "Fine", "1.0.0", "compatible");
        app.Forge.Incompatible.Add(1);
        app.Forge.Updates[2] = ApiForge.Version(2, "2.0.0");
        app.Forge.Updates[3] = ApiForge.Version(3, "2.0.0");
        app.Forge.NewestSpt = new SptRelease("5.0.8", "https://example.test/spt");
        Assert.Equal(HttpStatusCode.Unauthorized, (await app.GetAsync("versions")).Code);
        await app.SignedInAsync();

        var versions = (await app.GetAsync("versions")).Json;
        Assert.Equal(("5.0.0", "5.0.8", "3.0.0"), (Text(versions, "spt"), Text(versions, "newest"), Text(versions, "fika")));
        Assert.Equal("""{"panel":"99.0.0","spt":"5.0.7","fika":"3.0.0","unsupported":["Old"],"needUpdate":["Behind"],"unknown":["Mine"],"pinFits":true}""",
            versions.GetProperty("next").GetRawText());

        // The newest SPT is known from GitHub, and the user looks after the Forge's mods.
        app.Forge.Away = true;
        versions = (await app.GetAsync("versions")).Json;
        Assert.Equal(("5.0.8", null), (Text(versions, "newest"), Text(versions, "error")));
        Assert.Equal("""{"panel":"99.0.0","spt":"5.0.7","fika":"3.0.0","unsupported":[],"needUpdate":[],"unknown":["Behind","Fine","Mine","Old"],"pinFits":true}""",
            versions.GetProperty("next").GetRawText());

        app.Forge.Down = true;
        versions = (await app.GetAsync("versions")).Json;
        Assert.Equal("5.0.0", Text(versions, "spt"));
        Assert.StartsWith("Not everything could be checked.", Text(versions, "error"));
    }
}
