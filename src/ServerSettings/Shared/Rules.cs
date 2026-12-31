using System.Text.Json;

namespace ServerSettings.Shared;

/// <summary>One setting of a client mod that the server decides.</summary>
/// <param name="File">In the folder BepInEx/config.</param>
/// <param name="Always">Whether it must stay like this. Otherwise each player gets it once and may change it.</param>
/// <param name="Round">A starting value is given again when this is higher than what the player got before.</param>
public sealed record SettingRule(string File, string Section, string Key, string Value, bool Always, int Round);

/// <summary>A file that is sent whole.</summary>
/// <param name="From">In the folder of the plugin.</param>
/// <param name="To">In the folder BepInEx/config.</param>
public sealed record FileRule(string From, string To);

/// <summary>What the server decides about the settings of client mods. Made by the manager, and read in the game.</summary>
/// <param name="Server">Tells servers apart, because each counts its own rounds.</param>
public sealed record Rules(int Format, IReadOnlyList<SettingRule> Settings, IReadOnlyList<FileRule> Files, string Server = "")
{
    public const int CurrentFormat = 1;
    public const string FileName = "rules.json";

    /// <summary>The rules, or null if they are damaged or made for another version.</summary>
    public static Rules? Read(string json)
    {
        try
        {
            return JsonSerializer.Deserialize<Rules>(json) is { Format: CurrentFormat, Settings: not null, Files: not null } rules
                && rules.Settings.All(s => s is { File: not null, Section: not null, Key: not null, Value: not null })
                && rules.Files.All(f => f is { From: not null, To: not null }) ? rules : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    public string Write() => JsonSerializer.Serialize(this, new JsonSerializerOptions { WriteIndented = true });
}
