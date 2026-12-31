using ServerSettings.Shared;

namespace Manager.Core.ClientSettings;

/// <summary>Makes the rules for the players' games. Only what was chosen gets into them.</summary>
public static class SettingRules
{
    private const string Config = "BepInEx/config/";

    /// <summary>The folder beside the rules with the files that are sent whole.</summary>
    public const string FilesFolder = "files";

    public static Rules Of(IReadOnlyList<ClientFileState> files) => new(Rules.CurrentFormat,
        [.. files.Where(file => !file.Whole).SelectMany(RulesOf)],
        [.. files.Where(IsCopiedInGame).Select(InConfig).Select(path => new FileRule($"{FilesFolder}/{path}", path))]);

    /// <summary>
    /// Whether our plugin has to put this file in place, because sync mods do not send the folder it belongs in.
    /// </summary>
    public static bool IsCopiedInGame(ClientFileState file) => file is { Whole: true, File: NarcoNet.FileRule.Always } && IsInConfig(file);

    public static bool IsInConfig(ClientFileState file) => file.Path.StartsWith(Config);

    public static string InConfig(ClientFileState file) => file.Path[Config.Length..];

    private static IEnumerable<SettingRule> RulesOf(ClientFileState file) =>
        from entry in new CfgText(file.Text).Entries
        let choice = file.Choices.FirstOrDefault(c => c.Section == entry.Section && c.Key == entry.Key)
        where choice is { Choice: not Choice.Own }
        select new SettingRule(InConfig(file), entry.Section, entry.Key, entry.Value, choice.Choice == Choice.Must, choice.Round);
}
