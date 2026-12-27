using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Manager.Core;
using Manager.Core.Files;
using Manager.Core.Svm;

namespace Manager.Tests;

public sealed class SvmPresetsTests : IDisposable
{
    private static readonly SvmCatalogue Catalogue = SvmCatalogue.Current;

    private readonly string _temp = Directory.CreateTempSubdirectory("svm-tests-").FullName;
    private readonly ManagerPaths _paths;
    private readonly string _folder;
    private readonly SvmPresets _presets;

    public SvmPresetsTests()
    {
        _paths = new ManagerPaths(Path.Combine(_temp, "spt"), Path.Combine(_temp, "data"));
        Directory.CreateDirectory(_paths.DataDir);
        _folder = Path.Combine(_paths.UserMods, "[SVM] Server Value Modifier");
        Directory.CreateDirectory(_folder);
        File.WriteAllText(Path.Combine(_folder, "ServerValueModifier.dll"), "");
        _presets = new SvmPresets(_paths, new FileEditor(_paths, [new ServerModArea(_paths)]), Catalogue);
    }

    public void Dispose() => Directory.Delete(_temp, recursive: true);

    private string FileOf(string name) => Path.Combine(_folder, "Presets", name + ".json");
    private JsonNode Json(string name) => JsonNode.Parse(File.ReadAllText(FileOf(name)))!;

    private static Dictionary<string, JsonElement> Values(params (string Path, object Value)[] values) =>
        values.ToDictionary(value => value.Path, value => JsonSerializer.SerializeToElement(value.Value));

    private void Put(string name, string text)
    {
        Directory.CreateDirectory(Path.Combine(_folder, "Presets"));
        File.WriteAllText(FileOf(name), text, new UTF8Encoding(encoderShouldEmitUTF8Identifier: true));
    }

    // The list itself

    [Fact]
    public void The_list_has_all_settings_and_each_makes_sense()
    {
        Assert.Equal(15, Catalogue.Sections.Count);
        Assert.Equal(881, Catalogue.Sections.SelectMany(s => s.Groups).SelectMany(g => g.Settings).Count());
        foreach (var setting in Catalogue.Settings.Values)
        {
            Assert.True(setting.Label is not null || setting.Quiet is not null || Catalogue.Sections.SelectMany(s => s.Groups).SelectMany(g => g.Rows)
                .Single(row => row.Settings.Contains(setting)).Label is not null, $"{setting.Path} has no name.");
            foreach (var other in new[] { setting.AtLeast, setting.Excludes }) Assert.True(other is null || Catalogue.Settings.ContainsKey(other));
            if (setting.Excludes is { } opposite) Assert.Equal(setting.Path, Catalogue.Settings[opposite].Excludes);
        }
        foreach (var key in SvmTexts.Keys(Catalogue).Where(key => !key.EndsWith("_TT", StringComparison.Ordinal)))
            Assert.True(SvmTexts.English.ContainsKey(key), key);
    }

    [Fact]
    public void A_new_preset_has_every_default_and_nothing_turned_on()
    {
        var made = _presets.Create("My server", null, Values(), "");
        Assert.Equal(Catalogue.Settings.Count, made.Values.Count);
        Assert.All(Catalogue.Settings.Values, setting =>
            Assert.True(JsonNode.DeepEquals(JsonNode.Parse(setting.Default.GetRawText()), JsonNode.Parse(made.Values[setting.Path].ToJsonString())), setting.Path));
        Assert.All(Catalogue.Sections, section => Assert.False((bool)made.Values[section.Switch]!));
        var file = Json("My server");
        Assert.Equal(50, (int)file["PresetVersion"]!);
        Assert.Null(file["PMC"]!["PMCNameList"]); // So that SVM uses its own names.
    }

    // Reading

    [Fact]
    public void A_preset_of_SVMs_program_is_read_and_what_is_unknown_stays()
    {
        Put("Friends", """{"PresetVersion":51,"PresetNotes":"For us\r\nonly","New":{"A":1},"Items":{"EnableItems":true,"Later":"x","ItemPriceMult":1000}}""");
        var shown = _presets.Open("Friends");
        Assert.Equal("For us\nonly", shown.Notes);
        Assert.True((bool)shown.Values["Items.EnableItems"]!);
        Assert.Equal(5m, (decimal)shown.Values["Items.ItemPriceMult"]!); // SVM does not go beyond its limit either.

        _presets.Save("Friends", shown.Version, Values(("Items.AllExaminedItems", true)), "a\nb");
        var file = Json("Friends");
        Assert.Equal((51, 1, "x", "a\r\nb"), ((int)file["PresetVersion"]!, (int)file["New"]!["A"]!, (string)file["Items"]!["Later"]!, (string)file["PresetNotes"]!));
        Assert.True((bool)file["Items"]!["EnableItems"]! && (bool)file["Items"]!["AllExaminedItems"]!);
        Assert.Equal([0xEF, 0xBB, 0xBF], File.ReadAllBytes(FileOf("Friends"))[..3]);
    }

    [Theory]
    [InlineData("{", "damaged")]
    [InlineData("[]", "not a preset")]
    [InlineData("""{"A":1,"A":2}""", "damaged")]
    [InlineData("{}", "older version")]
    [InlineData("""{"PresetVersion":49}""", "older version")]
    [InlineData("""{"PresetVersion":"50"}""", "older version")]
    public void Other_files_are_refused(string text, string message)
    {
        Put("Bad", text);
        Assert.Contains(message, Assert.Throws<FileRefusedException>(() => _presets.Open("Bad")).Message);
        Assert.Throws<FileRefusedException>(() => _presets.Use("Bad"));
        Assert.Throws<FileRefusedException>(() => _presets.Import("Copy", text));
        Assert.False(File.Exists(FileOf("Copy")));
    }

    [Fact]
    public void Values_of_a_wrong_kind_become_the_default()
    {
        Put("Odd", """{"PresetVersion":50,"Items":{"AllExaminedItems":"yes","ItemPriceMult":"a"},"Raids":[],"Custom":{"IDPrice":5}}""");
        var values = _presets.Open("Odd").Values;
        foreach (var path in new[] { "Items.AllExaminedItems", "Items.ItemPriceMult", "Custom.IDPrice" })
            Assert.Equal(Catalogue.Settings[path].Default.ToString(), values[path].ToString(), ignoreCase: true);
    }

    // Saving

    public static TheoryData<string, object> Impossible => new()
    {
        { "Items.AllExaminedItems", 1 }, { "Items.ItemPriceMult", "2" }, { "Items.ItemPriceMult", 5.1 }, { "Items.ItemPriceMult", 0 },
        { "Hideout.Stash.StashLvl1", 1.5 }, { "Raids.Season", 5 }, { "Raids.Season", -1 }, { "Quests.DailyQuests.Levels", "1,a,3,4,5,6,7" },
        { "Quests.DailyQuests.Levels", "1,2" }, { "Items.Nothing", true }, { "Custom.IDPrice", 3 },
    };

    [Theory]
    [MemberData(nameof(Impossible))]
    public void Impossible_values_are_refused_and_nothing_is_written(string path, object value)
    {
        Assert.True(path == "Items.Nothing" || Catalogue.Settings.ContainsKey(path), path);
        var made = _presets.Create("A", null, Values(), "");
        var before = File.ReadAllText(FileOf("A"));
        Assert.Throws<FileRefusedException>(() => _presets.Save("A", made.Version, Values((path, value)), ""));
        Assert.Equal(before, File.ReadAllText(FileOf("A")));
    }

    [Fact]
    public void Pairs_have_to_fit_together()
    {
        Assert.Throws<FileRefusedException>(() =>
            _presets.Create("A", null, Values(("Services.Prapor.ReturnTimeMin", 9), ("Services.Prapor.ReturnTimeMax", 8)), ""));
        Assert.Throws<FileRefusedException>(() => _presets.Create("A", null, Values(("Scav.HostileScavs", true), ("Scav.FriendlyScavs", true)), ""));
        _presets.Create("A", null, Values(("Scav.HostileScavs", true), ("Services.Prapor.ReturnTimeMin", 9), ("Services.Prapor.ReturnTimeMax", 9)), "");
    }

    [Fact]
    public void Lines_and_whole_numbers_are_written_as_SVM_reads_them()
    {
        _presets.Create("A", null, Values(("PMC.PMCNameList", "One\nTwo"), ("Raids.Season", 2.0), ("Quests.DailyQuests.Levels", "1, 2,3,4,5,6, 7")), "");
        var text = File.ReadAllText(FileOf("A"));
        Assert.Contains("""One\r\nTwo""", text);
        Assert.Contains("\"Season\": 2,", text);
        Assert.Contains("\"1,2,3,4,5,6,7\"", text);
        Assert.Equal("One\nTwo", (string)_presets.Open("A").Values["PMC.PMCNameList"]!);
    }

    [Fact]
    public void Saving_can_be_undone_but_not_over_someone_elses_change()
    {
        var first = _presets.Create("A", null, Values(), "");
        var second = _presets.Save("A", first.Version, Values(("Items.EnableItems", true)), "");
        Assert.True(second.CanUndo);
        Assert.Throws<FileChangedException>(() => _presets.Save("A", first.Version, Values(), ""));
        Assert.False((bool)_presets.Undo("A", second.Version).Values["Items.EnableItems"]!);
    }

    [Fact]
    public void A_copy_has_everything_of_the_first()
    {
        Put("First", """{"PresetVersion":50,"New":1,"Items":{"EnableItems":true}}""");
        Assert.True((bool)_presets.Create("Second", "First", Values(), "").Values["Items.EnableItems"]!);
        Assert.Equal(1, (int)Json("Second")["New"]!);
    }

    // Choosing, deleting and names

    [Fact]
    public void One_preset_or_none_is_used()
    {
        Assert.Null(_presets.Find()!.Active);
        _presets.Create("A", null, Values(), "");
        _presets.Use("A");
        Assert.Equal("""{"CurrentlySelectedPreset":"A"}""", JsonNode.Parse(File.ReadAllText(Path.Combine(_folder, "Loader", "loader.json")))!.ToJsonString());
        Assert.Equal("A", _presets.Find()!.Active);
        Assert.Contains("in use", Assert.Throws<FileRefusedException>(() => _presets.Delete("A")).Message);
        _presets.Use(null);
        Assert.Null(_presets.Find()!.Active);
        _presets.Delete("A");
        Assert.Empty(_presets.Find()!.Presets);
        Assert.Throws<FileRefusedException>(() => _presets.Use("A"));
    }

    [Theory]
    [InlineData("")]
    [InlineData("  ")]
    [InlineData("NULL")]
    [InlineData("../x")]
    [InlineData("a/b")]
    [InlineData("a.b")]
    [InlineData("a\nb")]
    [InlineData("a\n")]
    [InlineData("taken")]
    public void Bad_and_taken_names_are_refused(string name)
    {
        _presets.Create("Taken", null, Values(), "");
        if (name == "a\n") _presets.Create(name, null, Values(), ""); // Blanks at the ends do not count.
        else Assert.Throws<FileRefusedException>(() => _presets.Create(name, null, Values(), ""));
        Assert.All(Directory.GetFiles(Path.Combine(_folder, "Presets")), file => Assert.Matches(@"^(Taken|a)\.json$", Path.GetFileName(file)));
    }

    [Theory]
    [InlineData("../Loader/loader")]
    [InlineData("Missing")]
    public void Only_listed_presets_can_be_opened_or_deleted(string name)
    {
        Directory.CreateDirectory(Path.Combine(_folder, "Loader"));
        File.WriteAllText(Path.Combine(_folder, "Loader", "loader.json"), """{"PresetVersion":50}""");
        Assert.Throws<FileRefusedException>(() => _presets.Open(name));
        Assert.Throws<FileRefusedException>(() => _presets.Export(name));
        Assert.Throws<FileRefusedException>(() => _presets.Delete(name));
        Assert.True(File.Exists(Path.Combine(_folder, "Loader", "loader.json")));
    }

    [Fact]
    public void Without_SVM_there_is_nothing()
    {
        File.Delete(Path.Combine(_folder, "ServerValueModifier.dll"));
        Assert.Null(_presets.Find());
        Assert.Throws<FileRefusedException>(() => _presets.Create("A", null, Values(), ""));
        Assert.Throws<FileRefusedException>(() => _presets.Use(null));
    }

    [Fact]
    public void Links_are_not_followed()
    {
        var outside = Directory.CreateDirectory(Path.Combine(_temp, "outside")).FullName;
        File.WriteAllText(Path.Combine(outside, "x.json"), """{"PresetVersion":50}""");
        try
        {
            Directory.CreateSymbolicLink(Path.Combine(_folder, "Presets"), outside);
            Directory.CreateSymbolicLink(Path.Combine(_folder, "Loader"), outside);
        }
        catch (IOException)
        {
            return; // Windows allows links only to some users. Those of a release run on Linux.
        }
        Assert.Empty(_presets.Find()!.Presets);
        Assert.Throws<FileRefusedException>(() => _presets.Create("A", null, Values(), ""));
        Assert.Throws<FileRefusedException>(() => _presets.Use(null));
        Assert.Single(Directory.GetFiles(outside));
    }

    // Texts

    private const string Xaml = """
        <ResourceDictionary xmlns="http://schemas.microsoft.com/winfx/2006/xaml/presentation" xmlns:x="http://schemas.microsoft.com/winfx/2006/xaml" xmlns:System="clr-namespace:System;assembly=mscorlib">
            <System:String x:Key="Items">  Dinge
               und   mehr:</System:String>
            <System:String x:Key="NotNeeded">No</System:String>
        </ResourceDictionary>
        """;

    [Fact]
    public void Another_language_is_read_and_our_words_fill_the_gaps()
    {
        var texts = SvmTexts.Read(new MemoryStream(Encoding.UTF8.GetBytes(Xaml)), Catalogue);
        Assert.Equal("Dinge\nund mehr", texts["Items"]);
        Assert.Equal(SvmTexts.English["Hideout"], texts["Hideout"]);
        Assert.False(texts.ContainsKey("NotNeeded"));
    }

    [Fact]
    public void Languages_are_those_with_a_file()
    {
        Directory.CreateDirectory(Path.Combine(_folder, "Languages", "German"));
        Directory.CreateDirectory(Path.Combine(_folder, "Languages", "Empty"));
        File.WriteAllText(Path.Combine(_folder, "Languages", "German", "Dictionary-de.xaml"), Xaml);
        Assert.Equal(["German"], _presets.Find()!.Languages);
        using (var file = _presets.OpenLanguage("German")) Assert.NotNull(file);
        Assert.Null(_presets.OpenLanguage("../German"));
    }

    [Fact]
    public async Task SVMs_English_is_downloaded_once_and_only_if_it_is_the_right_file()
    {
        var content = Encoding.UTF8.GetBytes(Xaml);
        var web = new Web { Content = [1, 2] };
        var time = new FakeTime();
        SvmEnglish English() => new(new HttpClient(web), _paths, time, "http://test/x", Convert.ToHexStringLower(SHA256.HashData(content)));
        var english = English();

        Assert.Null(await english.ReadAsync(default));
        Assert.False(File.Exists(_paths.SvmEnglish));
        web.Content = content;
        Assert.Null(await english.ReadAsync(default)); // Not again so soon.
        Assert.Equal(1, web.Calls);
        Assert.Equal(content, await English().ReadAsync(default));
        web.Content = null;
        Assert.Equal(content, await English().ReadAsync(default)); // Kept.
        File.Delete(_paths.SvmEnglish);
        Assert.Null(await English().ReadAsync(default)); // No connection.
    }

    private sealed class Web : HttpMessageHandler
    {
        public byte[]? Content;
        public int Calls;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Calls++;
            return Content is null ? throw new HttpRequestException("down")
                : Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(Content) });
        }
    }
}
