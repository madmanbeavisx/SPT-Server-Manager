using System.Text.Json;
using System.Xml;
using Manager.Core.Svm;

namespace Manager.Web;

/// <param name="Texts">By the keys in the sections.</param>
/// <param name="Note">Why the texts are not the ones that were asked for, or null.</param>
internal sealed record SvmScreen(IReadOnlyList<SvmSection> Sections, IReadOnlyDictionary<string, string> Texts, string? Note);

/// <summary>SVM's settings on the page. Nothing is written while the mods change or SPT starts or stops.</summary>
internal interface ISvmEditing
{
    SvmView? Find();
    Task<SvmScreen> ScreenAsync(string language, CancellationToken ct);
    SvmPresetView Open(string name);
    string Export(string name);
    Task<SvmPresetView> SaveAsync(string name, string version, IReadOnlyDictionary<string, JsonElement> changes, string notes);
    Task<SvmPresetView> CreateAsync(string name, string? from, IReadOnlyDictionary<string, JsonElement> changes, string notes);
    Task<SvmPresetView> ImportAsync(string name, string text);
    Task<SvmPresetView> UndoAsync(string name, string version);
    Task UseAsync(string? name);
    Task DeleteAsync(string name);
}

internal sealed class SvmEditing(SvmPresets presets, SvmCatalogue catalogue, ISvmEnglish english, FileWrites writes) : ISvmEditing
{
    /// <summary>Our own names of the settings.</summary>
    public const string Simple = "simple";

    /// <summary>SVM's own English.</summary>
    public const string English = "English";

    public SvmView? Find() => presets.Find();

    public async Task<SvmScreen> ScreenAsync(string language, CancellationToken ct)
    {
        if (language == Simple) return new SvmScreen(catalogue.Sections, SvmTexts.English, null);
        await using var file = language == English
            ? await english.ReadAsync(ct) is { } content ? new MemoryStream(content) : null
            : presets.OpenLanguage(language);
        const string instead = "so the settings have the panel's own names.";
        if (file is null)
        {
            return Fallback(language == English
                ? "SVM's own English could not be downloaded from GitHub, " + instead
                : "SVM has no texts in this language any more, " + instead);
        }
        try
        {
            return new SvmScreen(catalogue.Sections, SvmTexts.Read(file, catalogue), null);
        }
        catch (XmlException)
        {
            return Fallback("SVM's texts in this language cannot be read, " + instead);
        }

        SvmScreen Fallback(string note) => new(catalogue.Sections, SvmTexts.English, note);
    }

    public SvmPresetView Open(string name) => presets.Open(name);

    public string Export(string name) => presets.Export(name);

    public Task<SvmPresetView> SaveAsync(string name, string version, IReadOnlyDictionary<string, JsonElement> changes, string notes) =>
        writes.RunAsync(() => presets.Save(name, version, changes, notes));

    public Task<SvmPresetView> CreateAsync(string name, string? from, IReadOnlyDictionary<string, JsonElement> changes, string notes) =>
        writes.RunAsync(() => presets.Create(name, from, changes, notes));

    public Task<SvmPresetView> ImportAsync(string name, string text) => writes.RunAsync(() => presets.Import(name, text));

    public Task<SvmPresetView> UndoAsync(string name, string version) => writes.RunAsync(() => presets.Undo(name, version));

    public Task UseAsync(string? name) => writes.RunAsync(() => { presets.Use(name); return true; });

    public Task DeleteAsync(string name) => writes.RunAsync(() => { presets.Delete(name); return true; });
}
