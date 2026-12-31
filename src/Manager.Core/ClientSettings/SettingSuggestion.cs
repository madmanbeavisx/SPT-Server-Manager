using System.Text.RegularExpressions;
using ServerSettings.Shared;

namespace Manager.Core.ClientSettings;

/// <summary>
/// Finds settings that are usually a matter of taste, such as keys. It is only a hint: the owner decides, and nothing is
/// saved because of it.
/// </summary>
public static partial class SettingSuggestion
{
    private static readonly HashSet<string> Numbers = ["Int32", "Single", "Double", "Decimal", "Int64", "Int16", "Byte", "UInt32"];

    [GeneratedRegex(@"\p{Lu}+(?!\p{Ll})|\p{Lu}?\p{Ll}+|\p{L}+")]
    private static partial Regex Word();

    /// <summary>"keys", "position", "colour" or "volume" if the setting is usually personal, otherwise null.</summary>
    public static string? PersonalBecause(CfgEntry entry)
    {
        switch (entry.Type)
        {
            case "KeyboardShortcut" or "KeyCode": return "keys";
            case "Color" or "Color32": return "colour";
            case "Vector2" or "Vector3" or "Rect": return "position";
        }

        // The word alone is not enough: "Intel level key card" can be a tick box.
        var words = Word().Matches(entry.Key).Select(word => word.Value.ToLowerInvariant()).ToHashSet();
        var isText = entry.Type == "String" && entry.Choices is null or { Count: 0 };
        var isNumber = Numbers.Contains(entry.Type ?? "");
        var isChoice = entry.Choices is { Count: > 0 };
        if (isText && Has("hotkey", "keybind", "shortcut", "key", "hotkeys", "keybinds", "keys")) return "keys";
        if (isText && Has("color", "colour", "colors", "colours")) return "colour";
        if ((isNumber || isChoice) && Has("position", "offset", "anchor")) return "position";
        return (isNumber || isChoice) && Has("volume") ? "volume" : null;

        bool Has(params string[] any) => any.Any(words.Contains);
    }
}
