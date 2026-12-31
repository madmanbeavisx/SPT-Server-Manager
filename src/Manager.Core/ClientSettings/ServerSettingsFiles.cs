using System.Text;
using Manager.Core.NarcoNet;
using Manager.Core.Packs;
using Manager.Core.Server;
using ServerSettings.Shared;
using FileRule = Manager.Core.NarcoNet.FileRule;

namespace Manager.Core.ClientSettings;

/// <summary>
/// The settings for players as files to send. With a NarcoNet that takes care of single settings, these are only whole
/// files. Otherwise our plugin with its rules is among them if there is something for it to do.
/// </summary>
/// <param name="program">The folder with the plugin and the patcher in BepInEx, which come with the manager.</param>
public sealed class ServerSettingsFiles(
    ClientSettingsStore store, ManagerPaths paths, string program, NarcoNetSettingsFile? narcoNet = null) : IClientExtras
{
    private const string PluginFolder = "BepInEx/plugins/ServerSettings";
    private const string RulesFile = Rules.FileName;

    private static readonly string[] Program =
        [$"{PluginFolder}/ServerSettings.dll", "BepInEx/patchers/ServerSettings/ServerSettings.Patcher.dll"];

    private bool IsNarcoNets => narcoNet?.State == NarcoNetFileState.Ours;

    /// <summary>What players need for the choices to work.</summary>
    public IReadOnlyList<string> Needed => IsNarcoNets ? [] : [.. Program, $"{PluginFolder}/{RulesFile}"];

    /// <summary>The path under which players get a whole file.</summary>
    public string SentAs(ClientFileState file) => !IsNarcoNets && SettingRules.IsCopiedInGame(file)
        ? $"{PluginFolder}/{SettingRules.FilesFolder}/{SettingRules.InConfig(file)}" : file.Path;

    private readonly Lock _lock = new();

    public string Name => "Server Settings (from the server's owner)";

    public IReadOnlyList<ExtraClientFile> Files()
    {
        lock (_lock)
        {
            var all = store.All();
            if (IsNarcoNets) return all.Where(file => file.Whole).Select(ForNarcoNet).OfType<ExtraClientFile>().ToList();

            var files = all.Where(file => file is { Whole: true, File: FileRule.Always })
                .Select(file => new ExtraClientFile(SentAs(file), store.FileOf(file.Path)))
                .ToList();

            var rules = SettingRules.Of(all);
            if (rules.Settings.Count == 0 && rules.Files.Count == 0) return files;
            foreach (var path in Program)
            {
                var source = Path.Combine(program, path);
                if (!File.Exists(source)) throw new IOException("The Server Settings plugin is missing from this copy of the manager.");
                files.Add(new(path, source));
            }
            files.Add(new($"{PluginFolder}/{RulesFile}", Write((rules with { Server = store.Server }).Write())));
            return files;
        }
    }

    /// <summary>A whole file under its own path. Null if nobody gets it.</summary>
    private ExtraClientFile? ForNarcoNet(ClientFileState file)
    {
        var source = store.FileOf(file.Path);
        if (file.File == FileRule.Always) return new(file.Path, source);
        if (file.File == FileRule.Once) return new(file.Path, source, PackUse.InPlaceOfAMod); // A newer pack would replace the player's own.
        if (!file.WasSent) return null;

        var says = narcoNet!.Config.Says(file.Path);
        // Only while config.yaml really keeps it from everyone else.
        if (says.OnlyForGroups) return new(file.Path, source, PackUse.Never);
        // Not sent any more. If it were gone here too, NarcoNet would tell players to delete theirs.
        return SettingRules.IsInConfig(file) && says.Everyone.Rule == FileRule.Own ? new(file.Path, source, PackUse.Never) : null;
    }

    private string Write(string rules)
    {
        var folder = Path.Combine(paths.ClientSettings, "out");
        Directory.CreateDirectory(folder);
        var file = Path.Combine(folder, RulesFile);
        ConfigFiles.Replace(file, Encoding.UTF8.GetBytes(rules));
        return file;
    }
}
