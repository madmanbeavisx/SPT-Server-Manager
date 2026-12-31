using System.Text;
using ServerSettings.Shared;

namespace Manager.Core.ClientSettings;

/// <summary>Makes the text of NarcoNet's settings.yaml. Only what was chosen gets into it.</summary>
public static class NarcoNetRules
{
    private const string Config = "BepInEx/config/";

    // YAML only takes names of up to 1024 characters.
    private const int LongestName = 500;

    // NarcoNet refuses the whole file if one of these is in it. The others cannot be uploaded in the first place.
    private const string OwnFile = "com.madmanbeavis.narconet.client.cfg";

    private const string Head = "# Made by SPT Server Manager on its page \"Client mods\". Change it there, not here.\n";

    private sealed record Line(string Section, string Key, string Content);

    /// <summary>The text of settings.yaml, or null if nothing is chosen.</summary>
    /// <param name="groups">Those in config.yaml. Choices for others are left out.</param>
    /// <param name="managerId">Players may have notes about values from this server's Server Settings.</param>
    public static string? Of(IReadOnlyList<ClientFileState> files, IReadOnlyCollection<string> groups, string managerId)
    {
        files = files.Where(CanHaveRules).ToList();
        var text = Part("everyone", files.Select(file => Block(file, file.Menu, ForEveryone(file))))
            + string.Concat(groups.Select(group => Part(group, files.Select(file =>
                file.For(group) is { } part ? Block(file, part.Menu, ForGroup(file, part)) : ""))));
        return text.Length == 0 ? null : Nothing(managerId) + text;
    }

    /// <summary>The file with no choices in it, which gives all settings back to the players.</summary>
    public static string Nothing(string managerId) => $"{Head}takesOver: {Quoted(managerId)}\n";

    /// <summary>Whether the settings of a file can be locked, given or shown differently at all.</summary>
    public static bool CanHaveRules(ClientFileState file) => file.Path.StartsWith(Config)
        && file.Path.EndsWith(".cfg", StringComparison.OrdinalIgnoreCase)
        && !file.Path[Config.Length..].Equals(OwnFile, StringComparison.OrdinalIgnoreCase);

    private static string Part(string name, IEnumerable<string> blocks) =>
        string.Concat(blocks) is { Length: > 0 } content ? $"{name}:\n{content}" : "";

    private static string Block(ClientFileState file, MenuChoice? menu, List<Line> lines)
    {
        var name = $"  {Quoted(file.Path[Config.Length..])}:";
        if (lines.Count == 0) return menu is null ? "" : $"{name} {{ f12: {Word(menu.Value)} }}\n";
        var text = new StringBuilder(name).Append('\n');
        if (menu is not null) text.Append($"    f12: {Word(menu.Value)}\n");
        foreach (var section in lines.GroupBy(line => line.Section))
        {
            text.Append($"    {Quoted(section.Key)}:\n");
            foreach (var line in section) text.Append($"      {Quoted(line.Key)}: {{ {line.Content} }}\n");
        }
        return text.ToString();
    }

    private static List<Line> ForEveryone(ClientFileState file)
    {
        var chosen = file.Choices.ToDictionary(choice => (choice.Section, choice.Key));
        return Lines(file, entry => chosen.GetValueOrDefault((entry.Section, entry.Key)) is not { } choice ? ""
            : Content(choice.Choice == Choice.Own ? null : choice.Choice, entry.Value, choice.Round, choice.Menu));
    }

    private static List<Line> ForGroup(ClientFileState file, GroupPart part)
    {
        var others = file.Choices.Where(choice => choice.Choice != Choice.Own).Select(choice => (choice.Section, choice.Key)).ToHashSet();
        var chosen = part.Settings.ToDictionary(setting => (setting.Section, setting.Key));
        return Lines(file, entry => chosen.GetValueOrDefault((entry.Section, entry.Key)) is not { } setting ? ""
            // If it is the player's own for everyone, there is nothing to take back.
            : Content(setting.Choice == Choice.Own && !others.Contains((entry.Section, entry.Key)) ? null : setting.Choice,
                setting.Value, setting.Round, setting.Menu));
    }

    // In the order of the file. A choice whose setting is gone from it is left out.
    private static List<Line> Lines(ClientFileState file, Func<CfgEntry, string> content) => new CfgText(file.Whole ? "" : file.Text).Entries
        .Where(entry => IsUsable(entry.Section) && IsUsable(entry.Key))
        .Select(entry => new Line(entry.Section, entry.Key, content(entry)))
        .Where(line => line.Content.Length > 0).ToList();

    private static bool IsUsable(string name) => CfgText.IsName(name) && name.Length <= LongestName;

    private static string Content(Choice? choice, string? value, int round, MenuChoice? menu) => string.Join(", ", new[]
    {
        choice switch
        {
            Choice.Own => "rule: own",
            Choice.Start => $"value: {Quoted(value ?? "")}, rule: start, round: {Math.Max(round, 1)}",
            Choice.Must => $"value: {Quoted(value ?? "")}, rule: locked",
            _ => null,
        },
        menu is null ? null : $"f12: {Word(menu.Value)}",
    }.OfType<string>());

    private static string Word(MenuChoice menu) => menu.ToString().ToLowerInvariant();

    /// <summary>As a JSON string, which YAML reads the same way. So nothing is taken for a number or a sign of YAML.</summary>
    private static string Quoted(string text)
    {
        var quoted = new StringBuilder("\"");
        foreach (var c in text)
            if (c is '"' or '\\') quoted.Append('\\').Append(c);
            else if (char.IsControl(c) || c is '\u2028' or '\u2029' or '\uFEFF' or '\uFFFE' or '\uFFFF') quoted.Append($"\\u{(int)c:X4}");
            else quoted.Append(c);
        return quoted.Append('"').ToString();
    }
}
