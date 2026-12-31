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

/// <param name="Round">Players get a starting value again when this is higher than before. Decided by the store.</param>
public sealed record SettingChoice(string Section, string Key, Choice Choice, int Round);

/// <summary>A settings file for players.</summary>
/// <param name="Path">Starts with BepInEx.</param>
/// <param name="Version">Says which text and choices these are. Needed to change them.</param>
/// <param name="Whole">Whether it can only be sent as it is, because it has no settings to choose from.</param>
/// <param name="Send">Whether a whole file is sent.</param>
/// <param name="Choices">Also of settings that are not in the file any more.</param>
public sealed record ClientFileState(string Path, string Text, string Version, bool Whole, bool Send,
    IReadOnlyList<SettingChoice> Choices, bool CanUndo);
