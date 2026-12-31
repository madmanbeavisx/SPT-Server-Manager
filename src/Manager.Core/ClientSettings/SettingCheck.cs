using System.Globalization;
using ServerSettings.Shared;

namespace Manager.Core.ClientSettings;

/// <summary>Finds values a mod would not take. BepInEx would silently use another one instead.</summary>
public static class SettingCheck
{
    private static readonly Dictionary<string, (decimal Min, decimal Max)> WholeNumbers = new()
    {
        ["SByte"] = (sbyte.MinValue, sbyte.MaxValue), ["Byte"] = (byte.MinValue, byte.MaxValue),
        ["Int16"] = (short.MinValue, short.MaxValue), ["UInt16"] = (ushort.MinValue, ushort.MaxValue),
        ["Int32"] = (int.MinValue, int.MaxValue), ["UInt32"] = (uint.MinValue, uint.MaxValue),
        ["Int64"] = (long.MinValue, long.MaxValue), ["UInt64"] = (ulong.MinValue, ulong.MaxValue),
    };

    /// <summary>What is wrong, or null.</summary>
    public static string? Mistake(CfgEntry entry, string value)
    {
        if (value.AsSpan().ContainsAny('\r', '\n', '\0')) return "The value must be one line.";
        if (value == entry.Default) return null; // What the mod wrote itself is right.
        if (entry.Choices.Count > 0) return ChoiceMistake(entry, value);
        if (entry.Type == "Boolean") return bool.TryParse(value, out _) ? null : "Choose true or false.";
        if (WholeNumbers.TryGetValue(entry.Type, out var limits))
            return decimal.TryParse(value, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var whole)
                && whole >= limits.Min && whole <= limits.Max ? RangeMistake(entry, (double)whole) : "Enter a whole number.";
        if (entry.Type is "Single" or "Double" or "Decimal")
            return double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out var number) && double.IsFinite(number)
                ? RangeMistake(entry, number) : "Enter a number, with a point and not a comma.";
        return null;
    }

    private static string? ChoiceMistake(CfgEntry entry, string value)
    {
        // Texts must be the same. For the other types BepInEx does not look at the letter case.
        var names = entry.Type == "String" ? StringComparer.Ordinal : StringComparer.OrdinalIgnoreCase;
        var chosen = entry.Several ? value.Split(',', StringSplitOptions.TrimEntries) : [value];
        return chosen.All(one => entry.Choices.Contains(one, names)) ? null : "Choose one of the values the mod allows.";
    }

    private static string? RangeMistake(CfgEntry entry, double number)
    {
        static bool Read(string? text, out double limit) => double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out limit);
        return Read(entry.Min, out var min) && number < min || Read(entry.Max, out var max) && number > max
            ? $"Enter a number from {entry.Min} to {entry.Max}." : null;
    }
}
