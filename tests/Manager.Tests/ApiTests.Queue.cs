using System.Net;
using System.Text.Json;
using Manager.Core.Forge;
using Manager.Core.GitHub;
using Manager.Core.Mods;

namespace Manager.Tests;

public sealed partial class ApiTests
{
    private static InstalledMod Mod(int id, string name, string version = "1.0.0", params int[] dependsOn) =>
        new(id, "guid." + id, name, version, id, false, dependsOn, [new InstalledFile($"m{id}/a.dll", "x")], []);

    private static ForgeDependency Need(int id, string name, string? version = "1.0.0", params ForgeDependency[] children) =>
        new(id, name, version is null ? null : ApiForge.Version(id, version), false, children);

    private static byte[] Server(string folder) => Archive(($"user/mods/{folder}/a.dll", folder));

    private static async Task<JsonElement> EnqueueAsync(ManagerApp app, string planId)
    {
        var answer = await app.PostAsync("queue/add", new { planId });
        Assert.True(answer.Code == HttpStatusCode.OK, answer.Json.ToString());
        return await QueueAsync(app);
    }

    private static async Task<JsonElement> QueueAsync(ManagerApp app) => (await app.GetAsync("queue")).Json;

    private static string[] Entries(JsonElement queue) =>
        Items(queue, "entries").Select(e => $"{Text(e, "kind")} {Text(e, "name")} {Text(e, "version")}".TrimEnd()).ToArray();

    private static string[] Changes(JsonElement plan) =>
        Items(plan, "changes").Select(e => $"{Text(e, "kind")} {Text(e, "name")} {Text(e, "version")}".TrimEnd()).ToArray();

    private static string[] Warnings(JsonElement plan) => Items(plan, "warnings").Select(w => w.GetString()!).ToArray();

    private static async Task<JsonElement> ApplyQueueAsync(ManagerApp app)
    {
        var plan = await app.PostAsync("queue/plan");
        Assert.True(plan.Code == HttpStatusCode.OK, plan.Json.ToString());
        Assert.Equal(HttpStatusCode.Accepted, (await app.PostAsync("apply", new { planId = Text(plan.Json, "id") })).Code);
        return await app.IdleAsync();
    }

    private static async Task<string> UploadIdAsync(ManagerApp app, byte[] file, string name) =>
        Text((await UploadAsync(app, file, name)).Json, "id")!;

    private static string[] QueueFiles(ManagerApp app) =>
        Directory.Exists(app.Paths.Queue) ? Directory.GetFiles(app.Paths.Queue) : [];

    // Puts the files of mods in place that the list already has.
    private static ManagerApp WithFiles(ManagerApp app, params InstalledMod[] mods)
    {
        foreach (var file in mods.SelectMany(m => m.ServerFiles))
        {
            var path = Path.Combine(app.Paths.UserMods, file.Path);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, "old");
        }
        return app.WithFika(mods);
    }

    [Fact]
    public async Task A_mixed_queue_restarts_SPT_once()
    {
        var app = WithFiles(App(), Mod(1, "One"), Mod(2, "Two"));
        app.Forge.WithFika().Mod(1, "One", "2.0.0", "compatible", "user/mods/m1/a.dll")
            .Mod(3, "Three", "1.0.0", "compatible", "user/mods/m3/a.dll").Mod(4, "Library", "1.2.0", "compatible", "user/mods/m4/a.dll");
        app.Forge.Updates[1] = ApiForge.Version(1, "2.0.0");
        app.Forge.Dependencies[3] = [Need(4, "Library", "1.2.0")];
        app.GitHub.Release("a/b", "v1", ("Hub.zip", Server("hub")));
        await app.SignedInAsync();
        var calls = app.Spt.Calls.Length;

        await EnqueueAsync(app, await PlanIdAsync(app, "update", 1));
        await EnqueueAsync(app, await PlanIdAsync(app, "remove", 2));
        await EnqueueAsync(app, await PlanIdAsync(app, "install", 3));
        await EnqueueAsync(app, await UploadIdAsync(app, Server("up1"), "First.zip"));
        await EnqueueAsync(app, await UploadIdAsync(app, Server("up2"), "Second.zip"));
        var queue = await EnqueueAsync(app, Text((await app.PostAsync("github", new { link = "https://github.com/a/b" })).Json, "id")!);

        Assert.Equal(["update One 2.0.0", "remove Two", "install Three 1.0.0", "install First", "install Second", "install b 1"], Entries(queue));
        var extra = Assert.Single(Items(Items(queue, "entries").ElementAt(2), "extras"));
        Assert.Equal(("Library", "Three"), (Text(extra, "name"), Items(extra, "neededBy").Single().GetString()));
        Assert.Equal("1.0.0", Text(Items(queue, "entries").First(), "from"));
        Assert.Equal(calls, app.Spt.Calls.Length);

        var status = await ApplyQueueAsync(app);

        Assert.Null(Text(status, "lastError"));
        Assert.Equal(["stop", "start"], app.Spt.Calls[calls..]);
        Assert.Equal(["Fika part 2326", "Fika part 2357", "First", "Library", "One", "Second", "Three", "b"],
            app.Store.Load().Select(m => m.Name).Order(StringComparer.Ordinal));
        Assert.False(Directory.Exists(Path.Combine(app.Paths.UserMods, "m2")));
        Assert.Equal(3, app.Store.Load().Where(m => m.ModId < 0).Select(m => m.ModId).Distinct().Count());
        Assert.Empty(Entries(await QueueAsync(app)));
        Assert.Empty(QueueFiles(app));
        Assert.Empty(Uploads(app));
    }

    [Fact]
    public async Task A_rejected_queue_stays_with_its_files_and_can_be_applied_again()
    {
        var app = await App().WithFika().SignedInAsync();
        await EnqueueAsync(app, await UploadIdAsync(app, Server("up"), "First.zip"));
        app.Spt.OnStart = spt => spt.ModsRejected = Directory.Exists(Path.Combine(app.Paths.UserMods, "up"));

        var status = await ApplyQueueAsync(app);

        Assert.Contains("The previous mods are back.", Text(status, "lastError"));
        Assert.Equal(["install First"], Entries(await QueueAsync(app)));
        Assert.Single(QueueFiles(app));

        app.Spt.OnStart = null;
        app.Spt.ModsRejected = false;
        Assert.Null(Text(await ApplyQueueAsync(app), "lastError"));
        Assert.Empty(QueueFiles(app));
    }

    [Fact]
    public async Task A_damaged_upload_stays_in_the_queue()
    {
        var app = await App().WithFika().SignedInAsync();
        await EnqueueAsync(app, await UploadIdAsync(app, Server("up"), "First.zip"));
        var plan = (await app.PostAsync("queue/plan")).Json;
        File.WriteAllText(QueueFiles(app).Single(), "no archive");

        await app.PostAsync("apply", new { planId = Text(plan, "id") });

        Assert.Contains("No mods were changed.", Text(await app.IdleAsync(), "lastError"));
        Assert.Single(QueueFiles(app));
    }

    [Fact]
    public async Task The_queue_outlives_the_manager()
    {
        var app = await App().WithFika().SignedInAsync();
        await EnqueueAsync(app, await UploadIdAsync(app, Server("up"), "First.zip"));
        File.WriteAllText(Path.Combine(app.Paths.Queue, "orphan"), "x");
        await app.StopHostAsync();

        var again = await App().SignedInAsync();

        Assert.Equal(["install First"], Entries(await QueueAsync(again)));
        Assert.Single(QueueFiles(again));
        Assert.Null(Text(await ApplyQueueAsync(again), "lastError"));
        Assert.Contains(again.Store.Load(), m => m.Name == "First");
    }

    [Theory]
    [InlineData("{ broken")]
    [InlineData("""[{"Id":"7f2c1a50-0000-0000-0000-000000000000","Kind":0,"ModIds":[],"Name":"x","Version":null,"Extras":[],"Archive":{"File":"../mods.json","Adds":[]}}]""")]
    public async Task A_damaged_queue_does_not_stop_the_start(string text)
    {
        var app = App().WithFika();
        File.WriteAllText(app.Paths.QueueJson, text);
        await app.SignedInAsync();

        var queue = await QueueAsync(app);

        Assert.Empty(Entries(queue));
        Assert.Contains("could not be read", Text(queue, "trouble"));
        Assert.Equal("running", Text(await app.StatusAsync(), "state"));
        Assert.Equal(text, File.ReadAllText(Path.Combine(app.Paths.DataDir, "queue-unreadable.json")));
    }

    [Fact]
    public async Task A_queue_that_changed_after_the_question_is_not_applied()
    {
        var app = await App().WithFika().SignedInAsync();
        var queue = await EnqueueAsync(app, await UploadIdAsync(app, Server("up"), "First.zip"));
        var revision = (await app.StatusAsync()).GetProperty("queueRevision").GetInt64();
        var plan = (await app.PostAsync("queue/plan")).Json;
        Assert.True(plan.GetProperty("queued").GetBoolean());

        await app.PostAsync("queue/remove", new { id = Text(Items(queue, "entries").Single(), "id") });
        var answer = await app.PostAsync("apply", new { planId = Text(plan, "id") });

        Assert.Equal(HttpStatusCode.Conflict, answer.Code);
        Assert.NotEqual(revision, (await app.StatusAsync()).GetProperty("queueRevision").GetInt64());
        Assert.Empty(QueueFiles(app));
        Assert.Equal(HttpStatusCode.UnprocessableEntity, (await app.PostAsync("queue/plan")).Code);
    }

    [Fact]
    public async Task A_newer_request_replaces_the_older_one_for_the_same_mod()
    {
        var app = WithFiles(App(), Mod(1, "One"));
        app.Forge.Updates[1] = ApiForge.Version(1, "2.0.0");
        await app.SignedInAsync();

        await EnqueueAsync(app, await PlanIdAsync(app, "update", 1));
        Assert.Equal(["remove One"], Entries(await EnqueueAsync(app, await PlanIdAsync(app, "remove", 1))));
        await EnqueueAsync(app, await UploadIdAsync(app, Server("up"), "First.zip"));
        Assert.Equal(["remove One", "install Second"], Entries(await EnqueueAsync(app, await UploadIdAsync(app, Server("up"), "Second.zip"))));
        Assert.Single(QueueFiles(app));

        await app.PostAsync("queue/clear");
        Assert.Empty(Entries(await QueueAsync(app)));
        Assert.Empty(QueueFiles(app));
    }

    [Fact]
    public async Task A_mod_goes_together_with_those_that_need_it()
    {
        var app = WithFiles(App(), Mod(1, "One", "1.0.0", 2), Mod(2, "Library"));
        await app.SignedInAsync();
        Assert.Contains("add that removal to the queue first", (await app.PostAsync("plan", new { kind = "remove", modIds = new[] { 2 } })).Message);

        var queue = await EnqueueAsync(app, await PlanIdAsync(app, "remove", 1));
        var plan = (await app.PostAsync("plan", new { kind = "remove", modIds = new[] { 2 } })).Json;
        Assert.True(plan.GetProperty("queueOnly").GetBoolean());
        await EnqueueAsync(app, Text(plan, "id")!);

        // Alone it would leave One without its library.
        var alone = (await app.PostAsync("plan", new { kind = "remove", modIds = new[] { 2 } })).Json;
        Assert.Equal(HttpStatusCode.BadRequest, (await app.PostAsync("apply", new { planId = Text(alone, "id") })).Code);

        Assert.Null(Text(await ApplyQueueAsync(app), "lastError"));
        Assert.DoesNotContain(app.Store.Load(), m => m.ModId is 1 or 2);

        Assert.NotNull(Text(Items(queue, "entries").Single(), "id"));
    }

    [Fact]
    public async Task What_cannot_be_done_stays_and_the_others_go_ahead()
    {
        var app = WithFiles(App(), Mod(1, "One", "1.0.0", 2), Mod(2, "Library"));
        app.Forge.Mod(3, "Three", "1.0.0", "compatible", "user/mods/m3/a.dll");
        await app.SignedInAsync();
        var first = await EnqueueAsync(app, await PlanIdAsync(app, "remove", 1));
        await EnqueueAsync(app, await PlanIdAsync(app, "remove", 2));
        await EnqueueAsync(app, await PlanIdAsync(app, "install", 3));
        await app.PostAsync("queue/remove", new { id = Text(Items(first, "entries").Single(), "id") });

        var plan = (await app.PostAsync("queue/plan")).Json;
        Assert.Equal(["install Three 1.0.0"], Changes(plan));
        Assert.Contains(Warnings(plan), w => w == "Library is not removed: it is needed by One.");

        await ApplyQueueAsync(app);
        Assert.Equal(["remove Library"], Entries(await QueueAsync(app)));
    }

    [Fact]
    public async Task A_mod_can_be_replaced_by_its_upload_in_one_queue()
    {
        var app = WithFiles(App(), Mod(1, "One"));
        await app.SignedInAsync();
        await EnqueueAsync(app, await PlanIdAsync(app, "remove", 1));

        // It changes the same mod, so it takes the place of the removal.
        var queue = await EnqueueAsync(app, await UploadIdAsync(app, Archive(("user/mods/m1/a.dll", "new")), "One.zip"));
        Assert.StartsWith("update One", Assert.Single(Entries(queue)));

        Assert.Null(Text(await ApplyQueueAsync(app), "lastError"));
        Assert.Equal("new", File.ReadAllText(Path.Combine(app.Paths.UserMods, "m1", "a.dll")));
        Assert.True(app.Store.Load().Single(m => m.ModId == 1).OwnFile);
    }

    [Fact]
    public async Task An_upload_can_replace_two_mods_if_the_removal_of_one_is_in_the_queue()
    {
        var app = WithFiles(App(), Mod(1, "One"), Mod(2, "Two"));
        await app.SignedInAsync();
        var both = Archive(("user/mods/m1/a.dll", "new"), ("user/mods/m2/a.dll", "new"));
        Assert.Equal(HttpStatusCode.UnprocessableEntity, (await UploadAsync(app, both, "Both.zip")).Code);
        await EnqueueAsync(app, await PlanIdAsync(app, "remove", 2));

        await EnqueueAsync(app, await UploadIdAsync(app, both, "Both.zip"));

        Assert.Null(Text(await ApplyQueueAsync(app), "lastError"));
        Assert.Equal("new", File.ReadAllText(Path.Combine(app.Paths.UserMods, "m2", "a.dll")));
        Assert.DoesNotContain(app.Store.Load(), m => m.ModId == 2);
    }

    [Fact]
    public async Task Fika_in_the_queue_does_not_wait_for_the_Forge()
    {
        var app = WithFiles(App(), Mod(1, "One"));
        app.Forge.WithFika("3.0.1").Mod(3, "Three", "1.0.0", "compatible", "user/mods/m3/a.dll");
        foreach (var id in new[] { FikaMods.Server, FikaMods.Client }) app.Forge.Updates[id] = app.Forge.Mods[id].Version!;
        await app.SignedInAsync();
        await EnqueueAsync(app, await PlanIdAsync(app, "install", 3));
        await EnqueueAsync(app, await PlanIdAsync(app, "update", FikaMods.Server, FikaMods.Client));
        app.Forge.Away = true;

        Assert.Null(Text(await ApplyQueueAsync(app), "lastError"));

        Assert.Equal("3.0.1", app.Store.Load().Single(m => m.ModId == FikaMods.Server).Version);
        Assert.Equal(["install Three 1.0.0"], Entries(await QueueAsync(app)));
    }

    [Fact]
    public async Task Without_the_Forge_the_rest_still_works()
    {
        var app = WithFiles(App(), Mod(1, "One"));
        app.Forge.Mod(3, "Three", "1.0.0", "compatible", "user/mods/m3/a.dll");
        await app.SignedInAsync();
        await EnqueueAsync(app, await PlanIdAsync(app, "install", 3));
        await EnqueueAsync(app, await PlanIdAsync(app, "remove", 1));
        await EnqueueAsync(app, await UploadIdAsync(app, Server("up"), "First.zip"));
        app.Forge.Down = true;

        Assert.Equal(["remove One", "install First"], Changes((await app.PostAsync("queue/plan")).Json));
        await ApplyQueueAsync(app);

        Assert.Equal(["install Three 1.0.0"], Entries(await QueueAsync(app)));
    }

    [Fact]
    public async Task What_is_done_another_way_leaves_the_queue_for_good()
    {
        var app = await App().WithFika().SignedInAsync();
        app.Forge.Mod(3, "Three", "1.0.0", "compatible", "user/mods/m3/a.dll");
        await EnqueueAsync(app, await PlanIdAsync(app, "install", 3));
        await app.PostAsync("apply", new { planId = await PlanIdAsync(app, "install", 3) });
        await app.IdleAsync();
        Assert.Empty(Entries(await QueueAsync(app)));

        await app.PostAsync("apply", new { planId = await PlanIdAsync(app, "remove", 3) });
        await app.IdleAsync();
        Assert.Empty(Entries(await QueueAsync(app)));
    }

    [Fact]
    public async Task The_queue_cannot_be_changed_during_a_change_and_needs_a_sign_in()
    {
        var app = WithFiles(App(), Mod(1, "One"), Mod(2, "Two"));
        await app.SignedInAsync();
        await EnqueueAsync(app, await PlanIdAsync(app, "remove", 1));
        var held = app.Spt.HoldStop();
        await app.PostAsync("apply", new { planId = Text((await app.PostAsync("queue/plan")).Json, "id") });

        Assert.Equal(HttpStatusCode.Conflict, (await app.PostAsync("queue/clear")).Code);
        held.SetResult();
        await app.IdleAsync();

        app.Cookie = null;
        Assert.Equal(HttpStatusCode.Unauthorized, (await app.GetAsync("queue")).Code);
        Assert.Equal(HttpStatusCode.Unauthorized, (await app.PostAsync("queue/clear")).Code);
    }

    [Fact]
    public async Task A_GitHub_update_that_is_refused_stays_in_the_queue()
    {
        var app = WithFiles(App(), Mod(1, "One"));
        await app.SignedInAsync();
        app.GitHub.Release("a/b", "v1", ("Hub.zip", Server("hub")));
        await app.PostAsync("apply", new { planId = Text((await app.PostAsync("github", new { link = "https://github.com/a/b" })).Json, "id") });
        await app.IdleAsync();
        app.GitHub.Release("a/b", "v2", ("Hub.zip", Server("other")));
        await EnqueueAsync(app, await PlanIdAsync(app, "update", Uploaded(app).ModId));
        await EnqueueAsync(app, await PlanIdAsync(app, "remove", 1));

        var status = await ApplyQueueAsync(app);

        Assert.Contains("b was not updated", Text(status, "lastError"));
        Assert.Equal(["update b 2"], Entries(await QueueAsync(app)));
        Assert.DoesNotContain(app.Store.Load(), m => m.ModId == 1);
    }

    [Fact]
    public async Task Fika_is_one_entry()
    {
        var app = App().WithFika();
        app.Forge.WithFika("3.0.1");
        app.Forge.Updates[FikaMods.Server] = ApiForge.Version(FikaMods.Server, "3.0.1");
        app.Forge.Updates[FikaMods.Client] = ApiForge.Version(FikaMods.Client, "3.0.1");
        await app.SignedInAsync();

        Assert.Equal(["update Fika 3.0.1"], Entries(await EnqueueAsync(app, await PlanIdAsync(app, "update", FikaMods.Server, FikaMods.Client))));
        Assert.Null(Text(await ApplyQueueAsync(app), "lastError"));
        Assert.Empty(Entries(await QueueAsync(app)));
    }

    // ---- What installed mods need ----

    [Fact]
    public async Task A_needed_mod_that_was_taken_over_is_left_to_the_user()
    {
        var library = Mod(3, "Library") with { Version = "beta", Source = new GitHubSource("a", "library", "beta", "Library.zip") };
        var own = Mod(4, "Own library") with { OwnFile = true };
        var fits = library with { ModId = 5, Name = "Fits", Version = "2.0.0" };
        var app = WithFiles(App(), Mod(1, "One"), library, own, fits);
        app.Forge.Mod(1, "One", "2.0.0", "compatible", "user/mods/m1/a.dll");
        app.Forge.Updates[1] = ApiForge.Version(1, "2.0.0");
        app.Forge.Dependencies[1] = [Need(3, "Library", "2.0.0"), Need(4, "Own library", "2.0.0"), Need(5, "Fits", "2.0.0")];
        app.Forge.Accepted[1] = new() { [3] = ["2.0.0"], [4] = ["2.0.0"] };
        await app.SignedInAsync();

        Assert.Null(Text(Items((await app.GetAsync("mods")).Json, "mods").Single(m => Text(m, "name") == "One"), "lacks"));
        var plan = (await app.PostAsync("plan", new { kind = "update", modIds = new[] { 1 } })).Json;

        Assert.Equal(["update One 2.0.0"], Changes(plan));
        Assert.Contains("One asks for Library 2.0.0, but beta is installed and not from the Forge. It is left as it is.", Items(plan, "warnings").Select(w => w.GetString()));
        Assert.DoesNotContain(Items(plan, "warnings"), w => w.GetString()!.Contains("Fits"));
    }

    [Fact]
    public async Task Missing_and_old_dependencies_are_shown_and_can_be_fixed()
    {
        var app = WithFiles(App(), Mod(1, "One"), Mod(2, "Two"), Mod(3, "Old library"), Mod(5, "Five"), Mod(6, "Six"), Mod(7, "Seven"), Mod(-1, "Big-Brain"));
        app.Forge.Mod(4, "Library", "1.2.0", "compatible", "user/mods/m4/a.dll").Mod(3, "Old library", "2.0.0", "compatible", "user/mods/m3/a.dll");
        app.Forge.Dependencies[1] = [Need(4, "Library", "1.2.0")];
        app.Forge.Dependencies[2] = [Need(3, "Old library", "2.0.0")];
        app.Forge.Dependencies[5] = [Need(3, "Old library", "2.0.0")];
        app.Forge.Dependencies[6] = [Need(8, "Nowhere", null)];
        app.Forge.Dependencies[7] = [Need(9, "BigBrain")]; // Came as an upload.
        app.Forge.Accepted[2] = new() { [3] = ["2.0.0"] };
        app.Forge.Accepted[5] = new() { [3] = ["2.0.0", "1.0.0"] };
        await app.SignedInAsync();

        var rows = Items((await app.GetAsync("mods")).Json, "mods").ToDictionary(m => Text(m, "name")!);

        Assert.Equal("Needs Library, which is not installed.", Text(rows["One"], "lacks"));
        Assert.Equal(1, rows["One"].GetProperty("fix").GetInt32());
        Assert.Equal("Needs a newer Old library than 1.0.0.", Text(rows["Two"], "lacks"));
        Assert.Null(Text(rows["Five"], "lacks"));
        Assert.Equal("Needs Nowhere, which is not installed and has no version for SPT 5.0.0.", Text(rows["Six"], "lacks"));
        Assert.Equal(JsonValueKind.Null, rows["Six"].GetProperty("fix").ValueKind);
        Assert.Null(Text(rows["Seven"], "lacks"));

        var plan = (await app.PostAsync("plan", new { kind = "fix", modIds = new[] { 1 } })).Json;
        Assert.Equal(["install Library 1.2.0"], Changes(plan));
        Assert.Equal("One", Text(plan, "repairs"));
        await EnqueueAsync(app, Text(plan, "id")!);
        var queue = await EnqueueAsync(app, await PlanIdAsync(app, "fix", 2));
        Assert.Equal(["fix One", "fix Two"], Entries(queue));
        Assert.Null(Text(await ApplyQueueAsync(app), "lastError"));

        Assert.Equal(("1.2.0", "2.0.0"), (app.Store.Load().Single(m => m.ModId == 4).Version, app.Store.Load().Single(m => m.ModId == 3).Version));
        Assert.Empty(Entries(await QueueAsync(app)));
        rows = Items((await app.GetAsync("mods")).Json, "mods").ToDictionary(m => Text(m, "name")!);
        Assert.Null(Text(rows["One"], "lacks"));
        Assert.Null(Text(rows["Two"], "lacks"));
    }

    [Fact]
    public async Task A_fix_does_not_push_out_the_update_of_the_mod()
    {
        var app = WithFiles(App(), Mod(1, "One"));
        app.Forge.Mod(4, "Library", "1.2.0", "compatible", "user/mods/m4/a.dll");
        app.Forge.Dependencies[1] = [Need(4, "Library", "1.2.0")];
        app.Forge.Updates[1] = ApiForge.Version(1, "2.0.0");
        await app.SignedInAsync();
        await EnqueueAsync(app, await PlanIdAsync(app, "update", 1));

        var answer = await app.PostAsync("queue/add", new { planId = await PlanIdAsync(app, "fix", 1) });

        Assert.Equal(HttpStatusCode.UnprocessableEntity, answer.Code);
        Assert.Equal(["update One 2.0.0"], Entries(await QueueAsync(app)));
    }

    [Fact]
    public async Task Updates_are_shown_although_the_needs_are_not_known()
    {
        var app = WithFiles(App(), Mod(1, "One"));
        app.Forge.Updates[1] = ApiForge.Version(1, "2.0.0");
        app.Forge.NeedsDown = true;
        await app.SignedInAsync();

        var answer = (await app.GetAsync("mods")).Json;

        Assert.Equal("2.0.0", Text(Items(answer, "mods").Single(m => Text(m, "name") == "One"), "update"));
        Assert.Null(Text(answer, "updatesError"));
    }

    [Fact]
    public async Task The_question_says_who_needs_a_mod()
    {
        var app = await App().WithFika().SignedInAsync();
        app.Forge.Mod(1, "One", "1.0.0", "compatible").Mod(2, "Two", "1.0.0", "compatible").Mod(3, "Core", "1.0.0", "compatible");
        app.Forge.Dependencies[1] = [Need(2, "Two", "1.0.0", Need(3, "Core")), Need(3, "Core")];

        var plan = (await app.PostAsync("plan", new { kind = "install", modIds = new[] { 1 } })).Json;

        var neededBy = Items(plan, "changes").ToDictionary(c => Text(c, "name")!, c => c.GetProperty("neededBy"));
        Assert.Equal(["Two", "One"], neededBy["Core"].EnumerateArray().Select(n => n.GetString()));
        Assert.Equal(JsonValueKind.Null, neededBy["One"].ValueKind);
        var entry = Items(await EnqueueAsync(app, Text(plan, "id")!), "entries").Single();
        Assert.Equal(["Core", "Two"], Items(entry, "extras").Select(x => Text(x, "name")));
    }
}
