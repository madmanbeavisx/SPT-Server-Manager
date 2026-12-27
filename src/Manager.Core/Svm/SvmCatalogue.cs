using System.Text.Json;
using System.Text.Json.Serialization;

namespace Manager.Core.Svm;

/// <summary><see cref="Numbers"/> is a text with commas between numbers, and <see cref="Choice"/> a position in a list.</summary>
public enum SvmType { Bool, Int, Number, Text, Numbers, Choice }

/// <param name="Path">Its place in a preset, with dots between the names.</param>
/// <param name="AtLeast">Another setting that this one must not be below.</param>
/// <param name="Excludes">Another switch that cannot be on together with this one.</param>
/// <param name="KeepOwn">Whether SVM has a text of its own that is used if this one is left empty.</param>
/// <param name="Quiet">The text key of its name, if the page does not show it because it is clear from its place.</param>
public sealed record SvmSetting(
    string Path, SvmType Type, JsonElement Default, decimal? Min = null, decimal? Max = null, decimal? Step = null,
    string? Label = null, string? Tip = null, IReadOnlyList<string>? Choices = null, string? AtLeast = null,
    string? Excludes = null, bool KeepOwn = false, string? Quiet = null);

/// <param name="Heading">Whether this is only a title for the rows below it.</param>
public sealed record SvmRow(IReadOnlyList<SvmSetting> Settings, string? Label = null, string? Tip = null, bool Heading = false);

/// <param name="Switch">The setting that turns the group on, or null if it always is.</param>
public sealed record SvmGroup(string Label, IReadOnlyList<SvmRow> Rows, string? Switch = null, string? Tip = null)
{
    [JsonIgnore]
    public IEnumerable<SvmSetting> Settings => Rows.SelectMany(row => row.Settings);
}

public sealed record SvmSection(string Id, string Label, string Switch, IReadOnlyList<SvmGroup> Groups);

/// <summary>
/// The settings that SVM's own program (Greed) shows, in its order, with their limits. This list is ours. The texts of
/// SVM are not in it, only the names they have there: its licence does not allow to pass them on.
/// </summary>
/// <param name="Version">The version of SVM that this list was made for.</param>
public sealed record SvmCatalogue(string Version, IReadOnlyList<SvmSection> Sections)
{
    internal static readonly JsonSerializerOptions Format = new(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase) },
    };

    private static readonly JsonElement Off = JsonSerializer.SerializeToElement(false);

    private static readonly Lazy<SvmCatalogue> Loaded = new(() => Resource<SvmCatalogue>("settings.json"));

    public static SvmCatalogue Current => Loaded.Value;

    /// <summary>Every setting by its path, with the switches of sections and groups.</summary>
    [JsonIgnore]
    public IReadOnlyDictionary<string, SvmSetting> Settings => field ??= Sections
        .SelectMany(section => section.Groups
            .SelectMany(group => group.Settings.Concat(SwitchOf(group.Switch, group.Label)))
            .Concat(SwitchOf(section.Switch, section.Label)))
        .ToDictionary(setting => setting.Path);

    internal static T Resource<T>(string name)
    {
        using var stream = typeof(SvmCatalogue).Assembly.GetManifestResourceStream("Svm." + name)!;
        return JsonSerializer.Deserialize<T>(stream, Format)!;
    }

    private static IEnumerable<SvmSetting> SwitchOf(string? path, string label) =>
        path is null ? [] : [new SvmSetting(path, SvmType.Bool, Off, Label: label)];
}
