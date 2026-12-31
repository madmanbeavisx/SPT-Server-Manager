using System.Text.Json.Serialization;
using Manager.Core.NarcoNet;

namespace Manager.Core.ClientSettings;

/// <summary>What players get of a setting.</summary>
public enum Choice
{
    /// <summary>Nothing. The setting is the player's own.</summary>
    Own,

    /// <summary>The value one time. After that it is the player's own.</summary>
    Start,

    /// <summary>The value at every start, and a change is put back.</summary>
    Must,
}

/// <summary>How a setting looks in the F12 menu.</summary>
public enum MenuChoice
{
    Shown,

    /// <summary>Players see it but cannot change it.</summary>
    Greyed,
    Hidden,
}

/// <param name="Round">
/// Players get a starting value again when this is higher than before. Decided by the store. 0 if it never had one.
/// </param>
/// <param name="Menu">Null for what NarcoNet decides: greyed out if it must match, otherwise shown.</param>
public sealed record SettingChoice(string Section, string Key, Choice Choice, int Round,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] MenuChoice? Menu = null);

/// <summary>What is different about a setting for a group.</summary>
/// <param name="Choice">Null if it is as for everyone.</param>
/// <param name="Value">The group's own value, for <see cref="Choice.Start"/> and <see cref="Choice.Must"/>.</param>
/// <param name="Menu">Null if it is as for everyone.</param>
public sealed record GroupSetting(string Section, string Key, Choice? Choice, string? Value, int Round, MenuChoice? Menu)
{
    [JsonIgnore]
    public bool IsDifferent => Choice is not null || Menu is not null;
}

/// <summary>What is different about a file for a group.</summary>
/// <param name="Menu">For the whole file. Null if it is as for everyone.</param>
/// <param name="File">For a file that is sent as a whole. Null if it is as for everyone.</param>
public sealed record GroupPart(IReadOnlyList<GroupSetting> Settings, MenuChoice? Menu = null, FileRule? File = null, int FileRound = 0)
{
    [JsonIgnore]
    public bool IsDifferent => Settings.Count > 0 || Menu is not null || File is not null;
}

/// <summary>A settings file for players.</summary>
/// <param name="Path">Starts with BepInEx.</param>
/// <param name="Version">Says which text and choices these are. Needed to change them.</param>
/// <param name="Whole">Whether it can only be sent as it is, because it has no settings to choose from.</param>
/// <param name="Send">Whether a whole file is sent.</param>
/// <param name="Choices">Also of settings that are not in the file any more.</param>
/// <param name="Menu">For all settings of the file in the F12 menu.</param>
/// <param name="File">How a whole file is sent.</param>
/// <param name="FileRound">Players get a file again when this is higher than before.</param>
/// <param name="Groups">Only groups for which something is different, also if there is no such group any more.</param>
/// <param name="WasSent">Whether players may have it as a whole from here, now or earlier.</param>
public sealed record ClientFileState(string Path, string Text, string Version, bool Whole, bool Send,
    IReadOnlyList<SettingChoice> Choices, bool CanUndo, MenuChoice? Menu = null, FileRule File = FileRule.Own, int FileRound = 0,
    IReadOnlyDictionary<string, GroupPart>? Groups = null, bool WasSent = false)
{
    /// <summary>What is different for a group, or null.</summary>
    public GroupPart? For(string group) => Groups?.FirstOrDefault(part => part.Key.Equals(group, StringComparison.OrdinalIgnoreCase)).Value;
}
