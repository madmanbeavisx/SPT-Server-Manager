using System.Net;
using System.Text.Json;
using Manager.Core.Svm;

namespace Manager.Tests;

public sealed partial class ApiTests
{
    private async Task<(ManagerApp App, string Folder)> AppWithSvmAsync(byte[]? english = null)
    {
        var app = new ManagerApp(_temp) { English = new FakeEnglish(english) }.WithFika();
        _apps.Add(app);
        var folder = Path.Combine(app.Paths.UserMods, "[SVM] Server Value Modifier");
        Directory.CreateDirectory(folder);
        File.WriteAllText(Path.Combine(folder, "ServerValueModifier.dll"), "");
        return (await app.SignedInAsync(), folder);
    }

    [Fact]
    public async Task A_preset_of_SVM_is_made_changed_used_and_deleted()
    {
        var (app, folder) = await AppWithSvmAsync();
        var shown = (await app.GetAsync("svm")).Json;
        Assert.True(shown.GetProperty("installed").GetBoolean());
        Assert.Equal("2.3.0", Text(shown, "madeFor"));

        var made = await app.PostAsync("svm/save", new { name = "Ours", values = new Dictionary<string, object> { ["Items.EnableItems"] = true }, notes = "Hi" });
        Assert.Equal(HttpStatusCode.OK, made.Code);
        Assert.True(made.Json.GetProperty("values").GetProperty("Items.EnableItems").GetBoolean());
        Assert.Equal("Hi", Text(made.Json, "notes"));
        Assert.Equal(HttpStatusCode.UnprocessableEntity, (await app.PostAsync("svm/save", new { name = "ours" })).Code);

        var version = Text(made.Json, "version");
        var changed = await app.PostAsync("svm/save", new { name = "Ours", version, values = new Dictionary<string, object> { ["Items.ItemPriceMult"] = 2.5 } });
        Assert.Equal(2.5, changed.Json.GetProperty("values").GetProperty("Items.ItemPriceMult").GetDouble());
        Assert.Equal(HttpStatusCode.Conflict, (await app.PostAsync("svm/save", new { name = "Ours", version })).Code);
        var undone = await app.PostAsync("svm/undo", new { name = "Ours", version = Text(changed.Json, "version") });
        Assert.Equal(1, undone.Json.GetProperty("values").GetProperty("Items.ItemPriceMult").GetDouble());

        Assert.Equal(HttpStatusCode.OK, (await app.PostAsync("svm/use", new { name = "Ours" })).Code);
        Assert.Equal("Ours", Text((await app.GetAsync("svm")).Json, "active"));
        Assert.Equal(HttpStatusCode.UnprocessableEntity, (await app.PostAsync("svm/delete", new { name = "Ours" })).Code);
        Assert.Equal(HttpStatusCode.OK, (await app.PostAsync("svm/use", new { name = (string?)null })).Code);
        Assert.Equal(HttpStatusCode.OK, (await app.PostAsync("svm/delete", new { name = "Ours" })).Code);
        Assert.Empty(Directory.GetFiles(Path.Combine(folder, "Presets")));
        Assert.Equal(["start"], app.Spt.Calls); // It never restarts by itself.
    }

    [Fact]
    public async Task A_large_preset_is_imported_and_its_file_downloaded()
    {
        var (app, _) = await AppWithSvmAsync();
        var text = JsonSerializer.Serialize(new { PresetVersion = 50, PresetNotes = new string('x', 100_000) });
        Assert.Equal(HttpStatusCode.OK, (await app.PostAsync("svm/import", new { name = "Big one", text })).Code);
        var file = await app.GetAsync("svm/file?name=Big%20one");
        Assert.Equal(HttpStatusCode.OK, file.Code);
        Assert.Equal("attachment", file.Response.Content.Headers.ContentDisposition!.DispositionType);
        Assert.Equal(50, file.Json.GetProperty("PresetVersion").GetInt32());
        Assert.Equal(HttpStatusCode.BadRequest, (await app.PostAsync("svm/import", new { name = "x" })).Code);
        Assert.Equal(HttpStatusCode.BadRequest, (await app.PostAsync("svm/save", new { })).Code);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, (await app.GetAsync("svm/preset?name=x")).Code);
    }

    [Fact]
    public async Task The_settings_have_the_names_of_the_chosen_language_or_our_own()
    {
        var (app, _) = await AppWithSvmAsync("""<R xmlns:x="x"><S x:Key="Items">Stuff</S></R>"""u8.ToArray());
        async Task<(string? Items, JsonElement Json)> Screen(ManagerApp from, string language)
        {
            var json = (await from.GetAsync("svm/screen?language=" + language)).Json;
            return (Text(json.GetProperty("texts"), "Items"), json);
        }

        var own = await Screen(app, "simple");
        Assert.Equal(SvmTexts.English["Items"], own.Items);
        Assert.Equal(15, own.Json.GetProperty("sections").GetArrayLength());
        Assert.Equal("bool", Text(own.Json.GetProperty("sections")[0].GetProperty("groups")[0].GetProperty("rows")[0].GetProperty("settings")[0], "type"));
        Assert.Equal("Stuff", (await Screen(app, "English")).Items);
        Assert.Contains("any more", Text((await Screen(app, "Klingon")).Json, "note"));

        var (offline, _) = await AppWithSvmAsync();
        var fallback = await Screen(offline, "English");
        Assert.Equal(SvmTexts.English["Items"], fallback.Items);
        Assert.Contains("could not be downloaded", Text(fallback.Json, "note"));
        var (broken, _) = await AppWithSvmAsync("<!DOCTYPE x [<!ENTITY a SYSTEM 'file:///etc/passwd'>]><x>&a;</x>"u8.ToArray());
        Assert.Contains("cannot be read", Text((await Screen(broken, "English")).Json, "note"));
    }

    [Fact]
    public async Task Without_SVM_or_a_sign_in_there_are_no_presets()
    {
        var plain = await App().WithFika().SignedInAsync();
        Assert.False((await plain.GetAsync("svm")).Json.GetProperty("installed").GetBoolean());
        Assert.Equal(HttpStatusCode.UnprocessableEntity, (await plain.PostAsync("svm/save", new { name = "A" })).Code);
        plain.Cookie = null;
        foreach (var path in new[] { "svm", "svm/screen", "svm/preset?name=A", "svm/file?name=A" })
            Assert.Equal(HttpStatusCode.Unauthorized, (await plain.GetAsync(path)).Code);
        foreach (var path in new[] { "save", "import", "undo", "use", "delete" })
            Assert.Equal(HttpStatusCode.Unauthorized, (await plain.PostAsync("svm/" + path, new { name = "A" })).Code);
    }
}

internal sealed class FakeEnglish(byte[]? content) : ISvmEnglish
{
    public Task<byte[]?> ReadAsync(CancellationToken ct) => Task.FromResult(content);
}
