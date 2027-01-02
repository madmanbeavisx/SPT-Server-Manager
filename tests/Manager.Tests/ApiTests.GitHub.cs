using System.Net;
using System.Text.Json;
using Manager.Core.Mods;

namespace Manager.Tests;

/// <summary>Mods from GitHub. The links and the talk with GitHub are in GitHubTests.</summary>
public sealed partial class ApiTests
{
    private const string DroneLink = "https://github.com/pilot/Drone";

    private static Task<ManagerApp.Answer> LinkAsync(ManagerApp app, string link = DroneLink) => app.PostAsync("github", new { link });

    private static async Task<JsonElement> InstallLinkAsync(ManagerApp app, string link = DroneLink)
    {
        var plan = await LinkAsync(app, link);
        Assert.True(plan.Code == HttpStatusCode.OK, plan.Json.ToString());
        Assert.Equal(HttpStatusCode.Accepted, (await app.PostAsync("apply", new { planId = Text(plan.Json, "id") })).Code);
        return await app.IdleAsync();
    }

    private static async Task<JsonElement> RowAsync(ManagerApp app, string name) =>
        Items((await app.GetAsync("mods")).Json, "mods").Single(m => Text(m, "name") == name);

    [Fact]
    public async Task A_link_is_shown_first_and_then_installed()
    {
        var app = await App().WithFika().SignedInAsync();
        app.GitHub.Release("pilot/Drone", "v1.0.0", ("Drone-1.0.0.zip", Drone()));

        var plan = (await LinkAsync(app)).Json;

        var change = Assert.Single(Items(plan, "changes"));
        Assert.Equal(("install", "Drone", "1.0.0"), (Text(change, "kind"), Text(change, "name"), Text(change, "version")));
        Assert.Equal(["user/mods/Drone", "BepInEx/plugins/Drone"], Items(change, "adds").Select(a => a.GetString()));
        Assert.Equal(["The manager cannot tell whether this mod works with this SPT version and Fika, or whether it needs other mods."],
            Items(plan, "warnings").Select(w => w.GetString()));
        Assert.False(Directory.Exists(Path.Combine(app.Paths.UserMods, "Drone")));

        await app.PostAsync("apply", new { planId = Text(plan, "id") });
        var status = await app.IdleAsync();

        Assert.Equal(("running", null), (Text(status, "state"), Text(status, "lastError")));
        Assert.Equal("one", File.ReadAllText(Path.Combine(app.Paths.UserMods, "Drone", "drone.dll")));
        var row = await RowAsync(app, "Drone");
        Assert.Equal(("1.0.0", DroneLink), (Text(row, "version"), Text(row, "url")));
        Assert.False(row.GetProperty("uploaded").GetBoolean());
        Assert.Empty(Uploads(app));
    }

    [Fact]
    public async Task Several_archives_are_listed_to_choose_from()
    {
        var app = await App().WithFika().SignedInAsync();
        app.GitHub.Release("pilot/Drone", "v1.0.0", ("Drone-Full_v1.0.0.zip", Drone()), ("Drone-Lite-1.0.0.7z", Drone("lite")));

        var answer = (await LinkAsync(app)).Json;

        Assert.False(answer.TryGetProperty("changes", out _));
        var choices = Items(answer, "choices").ToList();
        Assert.Equal(["Drone-Full_v1.0.0.zip", "Drone-Lite-1.0.0.7z"], choices.Select(c => Text(c, "name")));
        Assert.True(choices[0].GetProperty("size").GetInt64() > 0);
        Assert.Empty(Uploads(app));

        await InstallLinkAsync(app, Text(choices[1], "link")!);
        Assert.Equal("Drone-Lite", Uploaded(app).Name);
        Assert.Equal("lite", File.ReadAllText(Path.Combine(app.Paths.UserMods, "Drone", "drone.dll")));
    }

    [Fact]
    public async Task A_release_without_an_archive_is_refused()
    {
        var app = await App().WithFika().SignedInAsync();
        app.GitHub.Release("pilot/Drone", "v1.0.0");

        var answer = await LinkAsync(app);

        Assert.Equal(HttpStatusCode.UnprocessableEntity, answer.Code);
        Assert.Contains("no zip or 7z", answer.Message);
    }

    [Fact]
    public async Task A_newer_link_updates_the_mod_and_keeps_changed_settings()
    {
        var app = await App().WithFika().SignedInAsync();
        app.GitHub.Release("pilot/Drone", "v1.0.0", ("Drone-1.0.0.zip", Drone()));
        await InstallLinkAsync(app);
        var before = Uploaded(app).ModId;
        File.WriteAllText(Path.Combine(app.Paths.UserMods, "Drone", "config.json"), "mine");
        app.GitHub.Release("pilot/Drone", "v2.0.0", ("Drone-2.0.0.zip", Drone("two")));

        var plan = (await LinkAsync(app)).Json;
        Assert.Equal("update", Text(Items(plan, "changes").Single(), "kind"));
        Assert.Contains(Items(plan, "warnings"), w => w.GetString()!.Contains("replaces Drone 1.0.0"));
        await app.PostAsync("apply", new { planId = Text(plan, "id") });
        await app.IdleAsync();

        Assert.Equal((before, "2.0.0"), (Uploaded(app).ModId, Uploaded(app).Version));
        Assert.Equal("two", File.ReadAllText(Path.Combine(app.Paths.UserMods, "Drone", "drone.dll")));
        Assert.Equal("mine", File.ReadAllText(Path.Combine(app.Paths.UserMods, "Drone", "config.json")));
    }

    [Fact]
    public async Task An_upload_over_it_makes_it_a_plain_upload()
    {
        var app = await App().WithFika().SignedInAsync();
        app.GitHub.Release("pilot/Drone", "v1.0.0", ("Drone-1.0.0.zip", Drone()));
        await InstallLinkAsync(app);

        var plan = (await UploadAsync(app, Drone("mine"))).Json;
        Assert.Contains(Items(plan, "warnings"), w => w.GetString()!.Contains("It no longer gets updates from GitHub."));
        await app.PostAsync("apply", new { planId = Text(plan, "id") });
        await app.IdleAsync();

        Assert.Null(Uploaded(app).Source);
        Assert.True((await RowAsync(app, "Drone-Warfare")).GetProperty("uploaded").GetBoolean());
    }

    [Fact]
    public async Task A_link_over_an_upload_gives_it_updates()
    {
        var app = await App().WithFika().SignedInAsync();
        app.GitHub.Release("pilot/Drone", "v1.0.0", ("Drone-1.0.0.zip", Drone("two")));
        await InstallUploadAsync(app, Drone());

        await InstallLinkAsync(app);

        Assert.Equal("v1.0.0", Uploaded(app).Source?.Tag);
    }

    // ---- Taking over a mod from the Forge ----

    private async Task<ManagerApp> WithForgeDroneAsync(params InstalledMod[] more)
    {
        var app = App().WithFika([.. more]);
        app.Forge.WithFika().Mod(7, "Seven", "1.0.0", "compatible", "user/mods/Drone/drone.dll");
        await app.SignedInAsync();
        await app.PostAsync("apply", new { planId = await PlanIdAsync(app, "install", 7) });
        await app.IdleAsync();
        return app;
    }

    private static InstalledMod Seven(ManagerApp app) => app.Store.Load().Single(m => m.ModId == 7);

    [Fact]
    public async Task A_link_takes_over_a_mod_from_the_Forge()
    {
        var app = await WithForgeDroneAsync();
        app.Store.Save(app.Store.Load().Select(m => m.ModId == 7 ? m with { DependsOn = [8] } : m).ToList());
        File.WriteAllText(Path.Combine(app.Paths.UserMods, "Drone", "drone.dll"), "one");
        app.GitHub.Release("pilot/Drone", "v2.0.0", ("Drone-2.0.0.zip", Drone("two")));
        app.Forge.Away = true;

        var plan = (await LinkAsync(app)).Json;

        var change = Assert.Single(Items(plan, "changes"));
        Assert.Equal(("update", "Seven", "2.0.0"), (Text(change, "kind"), Text(change, "name"), Text(change, "version")));
        Assert.StartsWith("This replaces Seven 1.0.0 from the Forge. Its updates then come from GitHub.", Items(plan, "warnings").First().GetString());
        await app.PostAsync("apply", new { planId = Text(plan, "id") });
        Assert.Null(Text(await app.IdleAsync(), "lastError"));

        var mod = Seven(app);
        Assert.Equal(("guid.7", "Seven", "2.0.0", "v2.0.0"), (mod.Guid, mod.Name, mod.Version, mod.Source?.Tag));
        Assert.Equal([8], mod.DependsOn);
        Assert.Equal("two", File.ReadAllText(Path.Combine(app.Paths.UserMods, "Drone", "drone.dll")));
        Assert.Equal(DroneLink, Text(await RowAsync(app, "Seven"), "url"));
    }

    [Fact]
    public async Task After_the_takeover_only_GitHub_is_asked()
    {
        var app = await WithForgeDroneAsync();
        app.Forge.Updates[7] = ApiForge.Version(7, "9.0.0");
        app.GitHub.Release("pilot/Drone", "v2.0.0", ("Drone-2.0.0.zip", Drone("two")));
        await InstallLinkAsync(app);
        app.Forge.AskedAbout.Clear();
        app.GitHub.Release("pilot/Drone", "v3.0.0", ("Drone-3.0.0.zip", Drone("three")));
        await app.PostAsync("updates/check");

        Assert.Equal("3.0.0", Text(await RowAsync(app, "Seven"), "update"));
        Assert.DoesNotContain(7, app.Forge.AskedAbout);
        await app.PostAsync("apply", new { planId = await PlanIdAsync(app, "update", 7) });
        await app.IdleAsync();
        Assert.Equal("3.0.0", Seven(app).Version);
    }

    [Fact]
    public async Task An_upload_takes_over_a_mod_from_the_Forge()
    {
        var app = await WithForgeDroneAsync();
        app.Forge.Updates[7] = ApiForge.Version(7, "9.0.0");

        var plan = (await UploadAsync(app, Drone("mine"))).Json;
        Assert.StartsWith("This replaces Seven 1.0.0 from the Forge. It then gets no updates from there.", Items(plan, "warnings").First().GetString());
        await app.PostAsync("apply", new { planId = Text(plan, "id") });
        await app.IdleAsync();

        Assert.Equal((7, true), (Seven(app).ModId, Seven(app).OwnFile));
        Assert.DoesNotContain(7, UploadedMods.ForgeVersions(app.Store.Load()).Keys);
        var row = await RowAsync(app, "Seven");
        Assert.True(row.GetProperty("uploaded").GetBoolean());
        Assert.Equal((null, null), (Text(row, "update"), Text(row, "url")));
        Assert.Contains("is not on the Forge", (await app.PostAsync("plan", new { kind = "update", modIds = new[] { 7 } })).Message);

        // A link gives it updates again.
        app.GitHub.Release("pilot/Drone", "v2.0.0", ("Drone-2.0.0.zip", Drone("two")));
        await InstallLinkAsync(app);
        Assert.Equal(("v2.0.0", false), (Seven(app).Source?.Tag, Seven(app).OwnFile));
    }

    [Fact]
    public async Task A_takeover_can_wait_in_the_queue()
    {
        var app = await WithForgeDroneAsync();
        app.GitHub.Release("pilot/Drone", "v2.0.0", ("Drone-2.0.0.zip", Drone("two")));
        app.Forge.Away = true;

        await app.PostAsync("queue/add", new { planId = Text((await LinkAsync(app)).Json, "id") });
        var plan = await app.PostAsync("queue/plan");
        Assert.True(plan.Code == HttpStatusCode.OK, plan.Json.ToString());
        await app.PostAsync("apply", new { planId = Text(plan.Json, "id") });
        await app.IdleAsync();

        Assert.Equal("2.0.0", Seven(app).Version);
        Assert.Empty(Items((await app.GetAsync("queue")).Json, "entries"));
    }

    [Fact]
    public async Task A_mod_that_only_adds_to_the_folder_of_another_takes_nothing_over()
    {
        var app = await WithForgeDroneAsync();
        app.GitHub.Release("pilot/Addon", "v1.0.0", ("Addon.zip", Archive(("BepInEx/plugins/Addon/a.dll", "a"), ("user/mods/Drone/addon.json", "{}"))));

        await InstallLinkAsync(app, "https://github.com/pilot/Addon");

        Assert.Equal(("1.0.0", null), (Seven(app).Version, Seven(app).Source));
        Assert.Equal("Addon", Uploaded(app).Name);
    }

    [Fact]
    public async Task An_archive_with_files_of_two_mods_or_of_Fika_is_refused()
    {
        var app = await WithForgeDroneAsync(Installed(8, "Eight") with { ServerFiles = [new InstalledFile("Eight/e.dll", "x")] });
        app.GitHub.Release("pilot/Both", "v1", ("Both.zip", Archive(("user/mods/Drone/drone.dll", "a"), ("user/mods/Eight/e.dll", "b"))));
        app.Store.Save(app.Store.Load().Select(m => m.ModId == FikaMods.Server ? m with { ServerFiles = [new InstalledFile("fika-server/fika.dll", "x")] } : m).ToList());
        app.GitHub.Release("pilot/Fika", "v1", ("Fika.zip", Archive(("user/mods/fika-server/fika.dll", "a"))));

        var both = await LinkAsync(app, "https://github.com/pilot/Both");
        var fika = await LinkAsync(app, "https://github.com/pilot/Fika");

        Assert.Equal(HttpStatusCode.UnprocessableEntity, both.Code);
        Assert.Contains("has files of Eight and Seven", both.Message.Replace("Seven and Eight", "Eight and Seven"));
        Assert.Contains("already has the file", fika.Message);
        Assert.Empty(Uploads(app));
    }

    [Fact]
    public async Task A_second_download_at_once_is_refused()
    {
        var app = await App().WithFika().SignedInAsync();
        app.GitHub.Release("pilot/Drone", "v1.0.0", ("Drone.zip", Drone()));
        var held = app.GitHub.HoldDownload();
        var first = LinkAsync(app);
        await held.Started;

        var second = await LinkAsync(app);
        held.Release();

        Assert.Equal(HttpStatusCode.Conflict, second.Code);
        Assert.Equal(HttpStatusCode.OK, (await first).Code);
        Assert.Single(Uploads(app));
    }

    [Fact]
    public async Task GitHub_that_is_down_and_bad_links_are_told()
    {
        var app = App().WithFika();
        Assert.Equal(HttpStatusCode.Unauthorized, (await LinkAsync(app)).Code);
        await app.SignedInAsync();
        app.GitHub.Down = "GitHub can't be reached.";

        var down = await LinkAsync(app);
        var bad = await LinkAsync(app, "https://example.test/a/b");

        Assert.Equal((HttpStatusCode.ServiceUnavailable, "GitHub can't be reached."), (down.Code, down.Message));
        Assert.Equal(HttpStatusCode.UnprocessableEntity, bad.Code);
    }

    [Fact]
    public async Task The_list_of_1_6_still_loads()
    {
        var app = App().WithFika();
        var path = app.Paths.ModsJson;
        File.WriteAllText(path, """
            [{ "ModId": -1, "Guid": "", "Name": "Old", "Version": "2026-01-01", "VersionId": 0, "BuiltIn": false,
               "DependsOn": [], "ServerFiles": [], "ClientFiles": [{ "Path": "BepInEx/plugins/Old/a.dll", "Sha256": "x" }] }]
            """);

        await app.SignedInAsync();

        Assert.True((await RowAsync(app, "Old")).GetProperty("uploaded").GetBoolean());
    }

    // ---- Updates ----

    private async Task<ManagerApp> WithDroneAsync(ManagerApp? app = null)
    {
        app ??= App().WithFika();
        await app.SignedInAsync();
        app.GitHub.Release("pilot/Drone", "v1.0.0", ("Drone-1.0.0.zip", Drone()));
        await InstallLinkAsync(app);
        return app;
    }

    // The page's button, which does not wait for the half hour to pass.
    private static async Task<JsonElement> CheckedAsync(ManagerApp app)
    {
        await app.PostAsync("updates/check");
        return (await app.GetAsync("mods")).Json;
    }

    private static string? UpdateOf(JsonElement mods, string name) => Text(Items(mods, "mods").Single(m => Text(m, "name") == name), "update");

    [Fact]
    public async Task A_new_release_is_offered_and_installed()
    {
        var app = await WithDroneAsync();
        Assert.Null(UpdateOf(await CheckedAsync(app), "Drone"));
        app.GitHub.Release("pilot/Drone", "v1.1.0", ("Drone-1.1.0.zip", Drone("two")));

        var mods = await CheckedAsync(app);
        Assert.Equal(("1.1.0", null), (UpdateOf(mods, "Drone"), Text(mods, "updatesError")));
        Assert.True(app.GitHub.Refreshes > 0);

        app.Forge.AskedAbout.Clear();
        var plan = (await app.PostAsync("plan", new { kind = "update", modIds = new[] { Uploaded(app).ModId } })).Json;
        var change = Items(plan, "changes").Single();
        Assert.Equal(("update", "Drone", "1.1.0"), (Text(change, "kind"), Text(change, "name"), Text(change, "version")));
        Assert.Contains(Items(plan, "warnings"), w => w.GetString()!.Contains("Drone is from GitHub"));
        Assert.Empty(app.Forge.AskedAbout);
        Assert.Empty(Uploads(app));

        await app.PostAsync("apply", new { planId = Text(plan, "id") });
        Assert.Null(Text(await app.IdleAsync(), "lastError"));

        Assert.Equal("two", File.ReadAllText(Path.Combine(app.Paths.UserMods, "Drone", "drone.dll")));
        Assert.Equal(("Drone", "1.1.0", "Drone-1.1.0.zip"), (Uploaded(app).Name, Uploaded(app).Version, Uploaded(app).Source!.File));
        Assert.Empty(Uploads(app));
    }

    [Fact]
    public async Task Without_a_clear_file_a_note_asks_for_the_link()
    {
        var app = await WithDroneAsync();
        app.GitHub.Release("pilot/Drone", "v2.0", ("A.zip", Drone()), ("B.zip", Drone()));

        var row = Items(await CheckedAsync(app), "mods").Single(m => Text(m, "name") == "Drone");

        Assert.Null(Text(row, "update"));
        Assert.Equal("There is an update, but it cannot be installed: it is not clear which file of release 2.0 to use. Paste the link of the right one.",
            Text(row, "note"));
        var plan = await app.PostAsync("plan", new { kind = "update", modIds = new[] { Uploaded(app).ModId } });
        Assert.Equal(HttpStatusCode.UnprocessableEntity, plan.Code);
        Assert.Contains("not clear which file", plan.Message);
    }

    [Fact]
    public async Task An_update_that_holds_another_mod_is_refused()
    {
        var app = await WithDroneAsync();
        app.GitHub.Release("pilot/Drone", "v2.0", ("Sorter.zip", Archive(("user/mods/Sorter/sorter.dll", "x"))));
        var stops = app.Spt.Calls.Length;

        await app.PostAsync("apply", new { planId = await PlanIdAsync(app, "update", Uploaded(app).ModId) });
        var status = await app.IdleAsync();

        Assert.Equal("Downloading Drone failed: The newest release seems to hold another mod. No mods were changed.", Text(status, "lastError"));
        Assert.Equal(stops, app.Spt.Calls.Length);
        Assert.Equal("1.0.0", Uploaded(app).Version);
        Assert.Empty(Uploads(app));

        // It is not offered again, until there is a newer one.
        var row = Items((await app.GetAsync("mods")).Json, "mods").Single(m => Text(m, "name") == "Drone");
        Assert.Null(Text(row, "update"));
        Assert.Contains("seems to hold another mod", Text(row, "note"));
        app.GitHub.Release("pilot/Drone", "v2.1", ("Drone.zip", Drone("two")));
        Assert.Equal("2.1", UpdateOf(await CheckedAsync(app), "Drone"));
    }

    [Fact]
    public async Task An_update_that_holds_another_mod_does_not_hold_up_the_others()
    {
        var app = await WithTwoUpdatesAsync();
        app.GitHub.Release("pilot/Drone", "v2.0", ("Sorter.zip", Archive(("user/mods/Sorter/sorter.dll", "x"))));

        await app.PostAsync("apply", new { planId = await PlanIdAsync(app, "update", Uploaded(app).ModId, 7) });
        var status = await app.IdleAsync();

        Assert.Equal("Drone was not updated: The newest release seems to hold another mod. The other mods were changed.", Text(status, "lastError"));
        Assert.Equal("2.0.0", app.Store.Load().Single(m => m.ModId == 7).Version);
        Assert.Equal("1.0.0", Uploaded(app).Version);
        Assert.Empty(Uploads(app));
    }

    [Fact]
    public async Task A_mod_with_only_pre_releases_is_not_an_error()
    {
        var app = await WithDroneAsync();
        app.GitHub.OnlyPreReleases = true;

        var mods = await CheckedAsync(app);

        Assert.Equal((null, null), (UpdateOf(mods, "Drone"), Text(mods, "updatesError")));
    }

    [Fact]
    public async Task A_link_is_a_question_for_now()
    {
        var app = await WithDroneAsync();

        Assert.Equal(1, app.GitHub.AskedNow);
    }

    private async Task<ManagerApp> WithTwoUpdatesAsync()
    {
        var app = App().WithFika(Installed(7, "Seven", client: "BepInEx/plugins/seven.dll"));
        app.Forge.WithFika().Mod(7, "Seven", "2.0.0", "compatible", "BepInEx/plugins/seven.dll");
        app.Forge.Updates[7] = ApiForge.Version(7, "2.0.0");
        await WithDroneAsync(app);
        app.GitHub.Release("pilot/Drone", "v1.1.0", ("Drone-1.1.0.zip", Drone("two")));
        return app;
    }

    [Fact]
    public async Task Update_all_takes_mods_from_both()
    {
        var app = await WithTwoUpdatesAsync();
        var starts = app.Spt.Calls.Count(c => c == "start");

        var plan = (await app.PostAsync("plan", new { kind = "update", modIds = new[] { Uploaded(app).ModId, 7 } })).Json;
        Assert.Equal(["Drone", "Seven"], Items(plan, "changes").Select(c => Text(c, "name")).Order());
        await app.PostAsync("apply", new { planId = Text(plan, "id") });
        Assert.Null(Text(await app.IdleAsync(), "lastError"));

        Assert.Equal(["1.1.0", "2.0.0"], app.Store.Load().Where(m => !FikaMods.Contains(m.ModId)).Select(m => m.Version).Order());
        Assert.Equal(starts + 1, app.Spt.Calls.Count(c => c == "start"));
    }

    [Fact]
    public async Task One_side_that_is_down_does_not_hold_up_the_other()
    {
        var app = await WithTwoUpdatesAsync();
        var both = new[] { Uploaded(app).ModId, 7 };

        app.GitHub.Down = "GitHub can't be reached.";
        var mods = await CheckedAsync(app);
        Assert.Equal((null, "2.0.0"), (UpdateOf(mods, "Drone"), UpdateOf(mods, "Seven")));
        Assert.Contains("GitHub can't be reached.", Text(mods, "updatesError"));
        var plan = (await app.PostAsync("plan", new { kind = "update", modIds = both })).Json;
        Assert.Equal("Seven", Text(Items(plan, "changes").Single(), "name"));
        Assert.Contains(Items(plan, "warnings"), w => w.GetString()!.Contains("GitHub can't be reached."));

        app.GitHub.Down = null;
        app.Forge.Away = true;
        mods = await CheckedAsync(app);
        Assert.Equal("1.1.0", UpdateOf(mods, "Drone"));
        Assert.Null(Text(mods, "updatesError"));
        Assert.Contains("The Forge can't be reached", Text(mods, "forgeNote"));
        plan = (await app.PostAsync("plan", new { kind = "update", modIds = both })).Json;
        Assert.Equal("Drone", Text(Items(plan, "changes").Single(), "name"));
        Assert.Contains(Items(plan, "warnings"), w => w.GetString()!.Contains("The Forge can't be reached."));

        app.GitHub.Down = "GitHub can't be reached.";
        var none = await app.PostAsync("plan", new { kind = "update", modIds = both });
        Assert.NotEqual(HttpStatusCode.OK, none.Code);
        Assert.Contains("The Forge can't be reached. GitHub can't be reached.", none.Message);
    }

    [Fact]
    public async Task A_failed_download_changes_nothing()
    {
        var app = await WithDroneAsync();
        app.GitHub.Release("pilot/Drone", "v1.1.0", ("Drone-1.1.0.zip", Drone("two")));
        var plan = await PlanIdAsync(app, "update", Uploaded(app).ModId);
        app.GitHub.DownloadTrouble = "The download from GitHub was cut off. Try again.";
        var calls = app.Spt.Calls.Length;

        await app.PostAsync("apply", new { planId = plan });
        var status = await app.IdleAsync();

        Assert.Equal("Downloading Drone failed: The download from GitHub was cut off. Try again. No mods were changed.", Text(status, "lastError"));
        Assert.Equal(calls, app.Spt.Calls.Length);
        Assert.Equal("1.0.0", Uploaded(app).Version);
        Assert.Empty(Uploads(app));
    }

    [Fact]
    public async Task The_page_is_told_that_it_downloads()
    {
        var app = await WithDroneAsync();
        app.GitHub.Release("pilot/Drone", "v1.1.0", ("Drone-1.1.0.zip", Drone("two")));
        var plan = await PlanIdAsync(app, "update", Uploaded(app).ModId);
        var held = app.GitHub.HoldDownload();

        await app.PostAsync("apply", new { planId = plan });
        await held.Started;
        Assert.Equal("Downloading Drone", Text(await app.StatusAsync(), "step"));

        held.Release();
        await app.IdleAsync();
    }
}
