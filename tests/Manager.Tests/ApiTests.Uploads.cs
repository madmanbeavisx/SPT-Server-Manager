using System.IO.Compression;
using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using Manager.Core.Mods;

namespace Manager.Tests;

public sealed partial class ApiTests
{
    private static byte[] Archive(params (string Path, string Text)[] files)
    {
        using var memory = new MemoryStream();
        using (var zip = new ZipArchive(memory, ZipArchiveMode.Create))
            foreach (var (path, text) in files)
            {
                using var writer = new StreamWriter(zip.CreateEntry(path).Open());
                writer.Write(text);
            }
        return memory.ToArray();
    }

    private static byte[] Drone(string text = "one") => Archive(
        ("SPT_Runtime/user/mods/Drone/drone.dll", text), ("SPT_Runtime/user/mods/Drone/config.json", text),
        ("BepInEx/plugins/Drone/client.dll", text));

    private static HttpRequestMessage UploadOf(HttpContent content, string name, string? type = "application/octet-stream")
    {
        content.Headers.ContentType = type is null ? null : new MediaTypeHeaderValue(type);
        var request = new HttpRequestMessage(HttpMethod.Post, "/api/upload?name=" + Uri.EscapeDataString(name)) { Content = content };
        request.Headers.Add("X-Manager", "1");
        return request;
    }

    private static Task<ManagerApp.Answer> UploadAsync(ManagerApp app, byte[] file, string name = "Drone-Warfare.zip") =>
        app.SendAsync(UploadOf(new ByteArrayContent(file), name));

    private static async Task<JsonElement> InstallUploadAsync(ManagerApp app, byte[] file, string name = "Drone-Warfare.zip")
    {
        var plan = await UploadAsync(app, file, name);
        Assert.True(plan.Code == HttpStatusCode.OK, plan.Json.ToString());
        Assert.Equal(HttpStatusCode.Accepted, (await app.PostAsync("apply", new { planId = Text(plan.Json, "id") })).Code);
        return await app.IdleAsync();
    }

    private static string[] Uploads(ManagerApp app) =>
        Directory.Exists(app.Paths.Uploads) ? Directory.GetFiles(app.Paths.Uploads) : [];

    private static InstalledMod Uploaded(ManagerApp app) => app.Store.Load().Single(m => m.ModId < 0);

    [Fact]
    public async Task An_upload_is_shown_first_and_then_installed()
    {
        var app = await App().WithFika().SignedInAsync();

        var plan = (await UploadAsync(app, Drone())).Json;

        var change = Assert.Single(Items(plan, "changes"));
        Assert.Equal(("install", "Drone-Warfare", null), (Text(change, "kind"), Text(change, "name"), Text(change, "version")));
        Assert.Equal(["user/mods/Drone", "BepInEx/plugins/Drone"], Items(change, "adds").Select(a => a.GetString()));
        Assert.Contains(Items(plan, "warnings"), w => w.GetString()!.Contains("Fika"));
        Assert.False(Directory.Exists(Path.Combine(app.Paths.UserMods, "Drone")));

        Assert.Equal(HttpStatusCode.Accepted, (await app.PostAsync("apply", new { planId = Text(plan, "id") })).Code);
        var status = await app.IdleAsync();

        Assert.Equal(("running", null), (Text(status, "state"), Text(status, "lastError")));
        Assert.Equal("one", File.ReadAllText(Path.Combine(app.Paths.UserMods, "Drone", "drone.dll")));
        var row = Items((await app.GetAsync("mods")).Json, "mods").Single(m => m.GetProperty("uploaded").GetBoolean());
        Assert.Equal(("Drone-Warfare", "2026-01-01", null), (Text(row, "name"), Text(row, "version"), Text(row, "url")));
        Assert.True(row.GetProperty("server").GetBoolean() && row.GetProperty("client").GetBoolean());
        using var pack = new ZipArchive(await (await app.SendAsync(new HttpRequestMessage(HttpMethod.Get, "/pack/" + Text(status, "packCode")))).Response.Content.ReadAsStreamAsync());
        Assert.Contains(pack.Entries, e => e.FullName == "BepInEx/plugins/Drone/client.dll");
        Assert.Empty(Uploads(app));
    }

    [Fact]
    public async Task A_client_only_upload_does_not_stop_SPT()
    {
        var app = await App().WithFika().SignedInAsync();

        await InstallUploadAsync(app, Archive(("BepInEx/plugins/Sorter/sorter.dll", "x")), "Sorter.zip");

        Assert.DoesNotContain("stop", app.Spt.Calls);
        Assert.Equal("Sorter", Uploaded(app).Name);
    }

    [Fact]
    public async Task A_newer_upload_updates_the_mod_and_keeps_changed_settings()
    {
        var app = await App().WithFika().SignedInAsync();
        await InstallUploadAsync(app, Drone());
        var before = Uploaded(app).ModId;
        File.WriteAllText(Path.Combine(app.Paths.UserMods, "Drone", "config.json"), "mine");

        var plan = (await UploadAsync(app, Drone("two"), "Drone-Warfare-2.zip")).Json;
        var change = Assert.Single(Items(plan, "changes"));
        Assert.Equal("update", Text(change, "kind"));
        Assert.Contains(Items(plan, "warnings"), w => w.GetString()!.Contains("replaces Drone-Warfare"));
        await app.PostAsync("apply", new { planId = Text(plan, "id") });
        await app.IdleAsync();

        Assert.Equal((before, "Drone-Warfare-2"), (Uploaded(app).ModId, Uploaded(app).Name));
        Assert.Equal("two", File.ReadAllText(Path.Combine(app.Paths.UserMods, "Drone", "drone.dll")));
        Assert.Equal("mine", File.ReadAllText(Path.Combine(app.Paths.UserMods, "Drone", "config.json")));
    }

    [Fact]
    public async Task Different_uploads_stay_apart_and_can_be_removed()
    {
        var app = await App().WithFika().SignedInAsync();
        await InstallUploadAsync(app, Drone());
        await InstallUploadAsync(app, Archive(("user/mods/Other/other.dll", "x")), "Other.zip");
        var drone = app.Store.Load().Single(m => m.Name == "Drone-Warfare").ModId;

        await app.PostAsync("apply", new { planId = await PlanIdAsync(app, "remove", drone) });
        await app.IdleAsync();

        Assert.Equal("Other", Uploaded(app).Name);
        Assert.False(Directory.Exists(Path.Combine(app.Paths.UserMods, "Drone")));
        Assert.True(File.Exists(Path.Combine(app.Paths.UserMods, "Other", "other.dll")));
    }

    [Fact]
    public async Task An_upload_that_fits_two_uploaded_mods_is_refused()
    {
        var app = await App().WithFika().SignedInAsync();
        await InstallUploadAsync(app, Drone());
        await InstallUploadAsync(app, Archive(("user/mods/Other/other.dll", "x")), "Other.zip");

        var answer = await UploadAsync(app, Archive(("user/mods/Drone/drone.dll", "x"), ("user/mods/Other/other.dll", "x")));

        Assert.Equal(HttpStatusCode.UnprocessableEntity, answer.Code);
        Assert.Contains("Drone-Warfare and Other", answer.Message);
    }

    [Fact]
    public async Task Files_of_another_mod_or_added_by_hand_are_refused_before_SPT_stops()
    {
        var app = App().WithFika();
        app.Forge.WithFika().Mod(7, "Seven", "1.0.0", "compatible", "user/mods/seven/seven.dll");
        await app.SignedInAsync();
        await app.PostAsync("apply", new { planId = await PlanIdAsync(app, "install", 7) });
        await app.IdleAsync();
        Directory.CreateDirectory(Path.Combine(app.Paths.UserMods, "hand"));
        var calls = app.Spt.Calls.Length;

        var other = await UploadAsync(app, Archive(("user/mods/Seven/seven.dll", "x")));
        var hand = await UploadAsync(app, Archive(("user/mods/hand/a.dll", "x")));

        Assert.Equal(HttpStatusCode.UnprocessableEntity, other.Code);
        Assert.Contains("Seven already has the file", other.Message);
        Assert.Contains("added by hand", hand.Message);
        Assert.Equal(calls, app.Spt.Calls.Length);
        Assert.Empty(Uploads(app));
    }

    [Fact]
    public async Task An_addon_with_the_licence_of_its_Forge_mod_can_be_uploaded()
    {
        const string folder = "BepInEx/plugins/UseItemsAnywhere/";
        var app = App().WithFika();
        app.Forge.WithFika().Mod(7, "Use Items Anywhere", "3.0.0", "compatible", folder + "LICENSE", folder + "UseItemsAnywhere.dll");
        await app.SignedInAsync();
        await app.PostAsync("apply", new { planId = await PlanIdAsync(app, "install", 7) });
        await app.IdleAsync();

        await InstallUploadAsync(app, Archive((folder + "LICENSE", "x"), (folder + "UseItemsAnywhereFika.dll", "x")), "Sync.zip");

        using var pack = new ZipArchive(File.OpenRead(Path.Combine(app.Paths.Pack, "player-pack.zip")));
        Assert.Equal([folder + "LICENSE", folder + "UseItemsAnywhere.dll", folder + "UseItemsAnywhereFika.dll"],
            pack.Entries.Select(e => e.FullName).Where(n => n.StartsWith(folder)).Order(StringComparer.Ordinal));
    }

    [Fact]
    public async Task Unusable_files_are_refused_and_not_kept()
    {
        var app = await App().WithFika().SignedInAsync();

        foreach (var (file, reason) in new[]
        {
            (Archive(("Loose.dll", "x")), "no mod files in user/mods or BepInEx"),
            (Archive(("BepInEx/plugins/ok.dll", "x"), ("../evil.dll", "x")), "unsafe"),
            ("not an archive"u8.ToArray(), "not a zip or 7z"),
            ([], "not a zip or 7z"),
        })
        {
            var answer = await UploadAsync(app, file);
            Assert.Equal(HttpStatusCode.UnprocessableEntity, answer.Code);
            Assert.Contains(reason, answer.Message);
            Assert.Empty(Uploads(app));
        }
    }

    [Theory]
    [InlineData(@"C:\mods\My Mod.7z", "My Mod")]
    [InlineData("../../etc/passwd.zip", "passwd")]
    [InlineData("a\nb.zip", "a b")]
    [InlineData(".zip", "Uploaded mod")]
    [InlineData("", "Uploaded mod")]
    public async Task The_name_comes_from_the_file(string file, string name)
    {
        var app = await App().WithFika().SignedInAsync();

        var plan = (await UploadAsync(app, Drone(), file)).Json;

        Assert.Equal(name, Text(Items(plan, "changes").Single(), "name"));
    }

    [Fact]
    public async Task Only_the_newest_waiting_upload_is_kept()
    {
        var app = await App().WithFika().SignedInAsync();
        var first = Text((await UploadAsync(app, Drone())).Json, "id");

        var second = Text((await UploadAsync(app, Drone("two"))).Json, "id");

        Assert.Single(Uploads(app));
        Assert.Equal(HttpStatusCode.NotFound, (await app.PostAsync("apply", new { planId = first })).Code);
        Assert.Equal(HttpStatusCode.Accepted, (await app.PostAsync("apply", new { planId = second })).Code);
        await app.IdleAsync();
        Assert.Equal("two", File.ReadAllText(Path.Combine(app.Paths.UserMods, "Drone", "drone.dll")));
    }

    [Fact]
    public async Task Another_change_throws_a_waiting_upload_away()
    {
        var app = App().WithFika();
        app.Forge.WithFika().Mod(7, "Seven", "1.0.0", "compatible", "BepInEx/plugins/seven.dll");
        await app.SignedInAsync();
        var seven = await PlanIdAsync(app, "install", 7);
        await UploadAsync(app, Drone());

        await app.PostAsync("apply", new { planId = seven });
        await app.IdleAsync();

        Assert.Empty(Uploads(app));
    }

    [Fact]
    public async Task What_an_earlier_run_left_is_cleared()
    {
        var app = App().WithFika();
        Directory.CreateDirectory(app.Paths.Uploads);
        File.WriteAllText(Path.Combine(app.Paths.Uploads, "old"), "x");

        await app.SignedInAsync();

        Assert.Empty(Uploads(app));
    }

    [Fact]
    public async Task The_Forge_never_hears_of_uploaded_mods()
    {
        var app = await App().WithFika().SignedInAsync();
        await InstallUploadAsync(app, Drone());
        app.Forge.AskedAbout.Clear();

        await app.GetAsync("mods");
        await app.PostAsync("plan", new { kind = "update", modIds = new[] { FikaMods.Server, FikaMods.Client } });

        Assert.NotEmpty(app.Forge.AskedAbout);
        Assert.All(app.Forge.AskedAbout, id => Assert.True(id > 0));
        var update = await app.PostAsync("plan", new { kind = "update", modIds = new[] { Uploaded(app).ModId } });
        Assert.Contains("Upload its new version", update.Message);
    }

    [Fact]
    public async Task Uploads_need_sign_in_the_header_and_the_right_type()
    {
        var app = App().WithFika();
        Assert.Equal(HttpStatusCode.Unauthorized, (await UploadAsync(app, Drone())).Code);
        await app.SignedInAsync();

        foreach (var type in new[] { "text/plain", "multipart/form-data", "application/json", null })
            Assert.Equal(HttpStatusCode.UnsupportedMediaType, (await app.SendAsync(UploadOf(new ByteArrayContent(Drone()), "a.zip", type))).Code);
        var bare = UploadOf(new ByteArrayContent(Drone()), "a.zip");
        bare.Headers.Remove("X-Manager");
        Assert.Equal(HttpStatusCode.BadRequest, (await app.SendAsync(bare)).Code);
        Assert.Empty(Uploads(app));
    }

    [Fact]
    public async Task An_upload_over_the_limit_is_refused_by_its_length()
    {
        var app = await App().WithFika().SignedInAsync();
        var request = UploadOf(new ByteArrayContent([1]), "a.zip");
        request.Content!.Headers.ContentLength = UploadFolder.MaxBytes + 1;

        var answer = await app.SendAsync(request);

        Assert.Equal(HttpStatusCode.RequestEntityTooLarge, answer.Code);
        Assert.Contains("1 GB", answer.Message);
    }

    [Fact]
    public async Task An_upload_without_a_length_is_cut_off_at_the_limit()
    {
        var paths = new Manager.Core.ManagerPaths(_temp, _temp);
        var uploads = new UploadFolder(paths, _ => { }, 10);

        await Assert.ThrowsAsync<Manager.Core.Archives.ModRefusedException>(() => uploads.SaveAsync(new MemoryStream(new byte[11]), default));
        Assert.Empty(Directory.GetFiles(paths.Uploads));
        Assert.Equal(10, new FileInfo(await uploads.SaveAsync(new MemoryStream(new byte[10]), default)).Length);
    }

    [Fact]
    public async Task The_real_web_server_takes_large_uploads()
    {
        var app = App().WithFika();
        app.UseKestrel(0);
        app.StartServer();
        await app.SignedInAsync();
        var filler = new byte[40 * 1024 * 1024]; // Over ASP.NET Core's own limit of 30 MB.
        Random.Shared.NextBytes(filler);
        var file = Archive(("user/mods/Big/big.dll", Convert.ToBase64String(filler)));

        Assert.Equal(HttpStatusCode.OK, (await UploadAsync(app, file, "Big.zip")).Code);
    }
}
