using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Manager.Core.Files;

namespace Manager.Core.Svm;

/// <summary>
/// The text of one preset, as SVM's own program would write it. What this version does not know stays in it.
/// </summary>
public sealed partial class SvmPreset
{
    /// <summary>SVM's own program does not open presets with a lower number.</summary>
    private const int PresetVersion = 50;
    private const int LongestText = 200_000;
    private const string VersionKey = "PresetVersion", NotesKey = "PresetNotes";

    private static readonly JsonDocumentOptions Strict = new() { AllowDuplicateProperties = false };

    private static readonly JsonSerializerOptions Indented = new()
    {
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    private readonly SvmCatalogue _catalogue;
    private readonly JsonObject _json;

    public SvmPreset(string text, SvmCatalogue catalogue)
    {
        _catalogue = catalogue;
        try
        {
            _json = JsonNode.Parse(text, documentOptions: Strict) as JsonObject ?? throw new JsonException();
        }
        catch (JsonException)
        {
            throw new FileRefusedException("This is not a preset of SVM, or it is damaged.");
        }
        if (Number(_json[VersionKey]) is not >= PresetVersion)
            throw new FileRefusedException("This preset is for an older version of SVM. Open and save it with SVM's own program first.");
    }

    /// <summary>A preset in which nothing is turned on.</summary>
    public static SvmPreset Empty(SvmCatalogue catalogue) => new($$"""{"{{VersionKey}}":{{PresetVersion}}}""", catalogue);

    public string Text => _json.ToJsonString(Indented);

    public string Notes => (_json[NotesKey] as JsonValue)?.TryGetValue(out string? notes) == true ? Shown(notes) : "";

    /// <summary>Every known setting. What is missing or makes no sense has SVM's default, as it has for SVM itself.</summary>
    public IReadOnlyDictionary<string, JsonNode> Values() =>
        _catalogue.Settings.Values.ToDictionary(setting => setting.Path, setting => Lenient(setting, Find(setting.Path)));

    /// <summary>
    /// Sets the given settings, and writes all others with the value that the page shows, so that a later version of
    /// SVM with other defaults changes nothing. Throws a <see cref="FileRefusedException"/> if a value is not possible.
    /// </summary>
    public void Set(IReadOnlyDictionary<string, JsonElement> changes, string notes)
    {
        if (notes.Length > LongestText) throw new FileRefusedException("The notes are too long.");
        if (changes.Keys.FirstOrDefault(path => !_catalogue.Settings.ContainsKey(path)) is { } unknown)
            throw new FileRefusedException($"There is no setting {unknown}.");
        var values = _catalogue.Settings.Values.ToDictionary(setting => setting.Path, setting =>
            changes.TryGetValue(setting.Path, out var value) ? Exact(setting, value) : Lenient(setting, Find(setting.Path)));
        Check(values);

        foreach (var (path, value) in values)
        {
            var setting = _catalogue.Settings[path];
            if (setting.KeepOwn && value.GetValue<string>().Length == 0) Remove(path);
            else Put(path, setting.Type == SvmType.Text ? Saved(value.GetValue<string>()) : value);
        }
        _json[NotesKey] = Saved(notes);
        _json[VersionKey] = Math.Max(PresetVersion, (int)(Number(_json[VersionKey]) ?? PresetVersion));
    }

    // What SVM does not check itself, and what then breaks or is silently left out.
    private void Check(IReadOnlyDictionary<string, JsonNode> values)
    {
        foreach (var setting in _catalogue.Settings.Values)
        {
            if (setting.AtLeast is { } other && Number(values[setting.Path]) < Number(values[other]))
                throw new FileRefusedException($"{setting.Path} is less than {other}.");
            if (setting.Excludes is { } opposite && (bool)values[setting.Path]! && (bool)values[opposite]!)
                throw new FileRefusedException($"{setting.Path} and {opposite} cannot both be on.");
        }
        foreach (var group in _catalogue.Sections.SelectMany(section => section.Groups))
        {
            var lists = group.Settings.Where(setting => setting.Type == SvmType.Numbers).ToList();
            var counts = lists.Select(setting => values[setting.Path].GetValue<string>().Count(c => c == ',')).Distinct();
            if (counts.Count() > 1) throw new FileRefusedException($"{group.Label}: the rewards by level need equally many numbers in each line.");
        }
    }

    /// <summary>A value from the page. It has to be right.</summary>
    private static JsonNode Exact(SvmSetting setting, JsonElement value)
    {
        switch (setting.Type)
        {
            case SvmType.Bool when value.ValueKind is JsonValueKind.True or JsonValueKind.False:
                return JsonValue.Create(value.GetBoolean());
            case SvmType.Text when value.ValueKind == JsonValueKind.String && value.GetString() is { Length: <= LongestText } text:
                return JsonValue.Create(text);
            case SvmType.Numbers when value.ValueKind == JsonValueKind.String:
                var list = Blanks().Replace(value.GetString()!, "");
                if (list.Length <= 2000 && NumberList().IsMatch(list)) return JsonValue.Create(list);
                throw new FileRefusedException($"{setting.Path} needs numbers with commas between them.");
            case SvmType.Int or SvmType.Number or SvmType.Choice when value.ValueKind == JsonValueKind.Number && value.TryGetDecimal(out var number):
                if (setting.Type != SvmType.Number && number != decimal.Truncate(number)) throw new FileRefusedException($"{setting.Path} needs a whole number.");
                var (min, max) = Limits(setting);
                if (number < min || number > max) throw new FileRefusedException($"{setting.Path} has to be between {min} and {max}.");
                return Create(setting, number);
            default:
                throw new FileRefusedException($"The value of {setting.Path} is not possible.");
        }
    }

    /// <summary>A value from a file, which someone may have written by hand.</summary>
    private static JsonNode Lenient(SvmSetting setting, JsonNode? node)
    {
        var usual = JsonValue.Create(setting.Default)!;
        if (node is not JsonValue value) return setting.Type is SvmType.Int or SvmType.Number or SvmType.Choice ? Create(setting, setting.Default.GetDecimal()) : usual;
        switch (setting.Type)
        {
            case SvmType.Bool:
                return value.TryGetValue(out bool on) ? JsonValue.Create(on) : usual;
            case SvmType.Text or SvmType.Numbers:
                return value.TryGetValue(out string? text) ? JsonValue.Create(Shown(text)) : usual;
            default:
                var (min, max) = Limits(setting);
                return Create(setting, Number(value) is { } number ? Math.Clamp(number, min, max) : setting.Default.GetDecimal());
        }
    }

    private static (decimal Min, decimal Max) Limits(SvmSetting setting) =>
        setting.Type == SvmType.Choice ? (0, setting.Choices!.Count - 1) : (setting.Min ?? int.MinValue, setting.Max ?? int.MaxValue);

    // SVM cannot read a preset with 5.0 where it wants a whole number.
    private static JsonNode Create(SvmSetting setting, decimal number) =>
        setting.Type == SvmType.Number ? JsonValue.Create(number) : JsonValue.Create((int)number);

    private static decimal? Number(JsonNode? node)
    {
        if (node is not JsonValue value || value.GetValueKind() != JsonValueKind.Number) return null;
        return decimal.TryParse(value.ToJsonString(), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var number) ? number : null;
    }

    // SVM only tells the names of PMCs apart by the line ends of Windows, which browsers do not send.
    private static string Saved(string text) => text.ReplaceLineEndings("\r\n");

    private static string Shown(string text) => text.ReplaceLineEndings("\n");

    private JsonNode? Find(string path)
    {
        JsonNode? node = _json;
        foreach (var name in path.Split('.')) node = (node as JsonObject)?[name];
        return node;
    }

    private void Put(string path, JsonNode value)
    {
        var names = path.Split('.');
        var parent = _json;
        foreach (var name in names[..^1])
        {
            if (parent[name] is not JsonObject next) parent[name] = next = [];
            parent = next;
        }
        parent[names[^1]] = value;
    }

    private void Remove(string path)
    {
        var end = path.LastIndexOf('.');
        (Find(path[..end]) as JsonObject)?.Remove(path[(end + 1)..]);
    }

    [GeneratedRegex(@"\s")]
    private static partial Regex Blanks();

    [GeneratedRegex(@"^-?\d{1,9}(\.\d{1,6})?(,-?\d{1,9}(\.\d{1,6})?)*$", RegexOptions.ECMAScript)]
    private static partial Regex NumberList();
}
