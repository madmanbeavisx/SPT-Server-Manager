using System.Text.RegularExpressions;
using System.Xml;
using System.Xml.Linq;

namespace Manager.Core.Svm;

/// <summary>
/// The names of SVM's settings. English ones are our own and always there. Other languages come from the files of the
/// installed SVM, and SVM's own English from its author's project (see <see cref="SvmEnglish"/>).
/// </summary>
public static partial class SvmTexts
{
    private const int LongestText = 1500;

    private static readonly Lazy<IReadOnlyDictionary<string, string>> Own =
        new(() => SvmCatalogue.Resource<Dictionary<string, string>>("english.json"));

    public static IReadOnlyDictionary<string, string> English => Own.Value;

    /// <summary>The texts of one of SVM's language files that the page needs. Ours are taken for missing ones.</summary>
    public static IReadOnlyDictionary<string, string> Read(Stream file, SvmCatalogue catalogue)
    {
        var settings = new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null, MaxCharactersInDocument = 2_000_000 };
        using var reader = XmlReader.Create(file, settings);
        var texts = new Dictionary<string, string>(English);
        var needed = Keys(catalogue).ToHashSet();
        foreach (var entry in XDocument.Load(reader).Root!.Elements())
        {
            var key = entry.Attributes().FirstOrDefault(attribute => attribute.Name.LocalName == "Key")?.Value;
            if (key is null || !needed.Contains(key)) continue;
            var text = string.Join('\n', entry.Value.Split('\n').Select(line => Blanks().Replace(line, " ").Trim())).Trim().TrimEnd(':').TrimEnd();
            if (text.Length > 0) texts[key] = text.Length > LongestText ? text[..LongestText] : text;
        }
        return texts;
    }

    internal static IEnumerable<string> Keys(SvmCatalogue catalogue) => catalogue.Sections
        .SelectMany(section => section.Groups.SelectMany(KeysOf).Append(section.Label))
        .OfType<string>();

    private static IEnumerable<string?> KeysOf(SvmGroup group) =>
        [group.Label, group.Tip, .. group.Rows.SelectMany(row => (string?[])[row.Label, row.Tip, .. row.Settings.SelectMany(KeysOf)])];

    private static IEnumerable<string?> KeysOf(SvmSetting setting) =>
        [setting.Label, setting.Tip, setting.Quiet, .. setting.Choices ?? []];

    [GeneratedRegex(@"[ \t\r]+")]
    private static partial Regex Blanks();
}
