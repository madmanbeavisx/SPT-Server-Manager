using System.Text;
using Manager.Core.Packs;
using Manager.Core.Server;
using ServerSettings.Shared;

namespace Manager.Core.ClientSettings;

/// <summary>
/// The settings for players as files to send: whole files, and our plugin with its rules if there is something for it
/// to do.
/// </summary>
/// <param name="program">The folder with the plugin and the patcher in BepInEx, which come with the manager.</param>
public sealed class ServerSettingsFiles(ClientSettingsStore store, ManagerPaths paths, string program) : IClientExtras
{
    private const string PluginFolder = "BepInEx/plugins/ServerSettings";
    private const string RulesFile = Rules.FileName;

    private static readonly string[] Program =
        [$"{PluginFolder}/ServerSettings.dll", "BepInEx/patchers/ServerSettings/ServerSettings.Patcher.dll"];

    /// <summary>What players need for the choices to work.</summary>
    public static IReadOnlyList<string> Needed { get; } = [.. Program, $"{PluginFolder}/{RulesFile}"];

    /// <summary>The path under which players get a whole file.</summary>
    public static string SentAs(ClientFileState file) => SettingRules.IsCopiedInGame(file)
        ? $"{PluginFolder}/{SettingRules.FilesFolder}/{SettingRules.InConfig(file)}" : file.Path;

    private readonly Lock _lock = new();

    public string Name => "Server Settings (from the server's owner)";

    public IReadOnlyList<ExtraClientFile> Files()
    {
        lock (_lock)
        {
            var all = store.All();
            var files = all.Where(file => file is { Whole: true, Send: true })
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

    private string Write(string rules)
    {
        var folder = Path.Combine(paths.ClientSettings, "out");
        Directory.CreateDirectory(folder);
        var file = Path.Combine(folder, RulesFile);
        ConfigFiles.Replace(file, Encoding.UTF8.GetBytes(rules));
        return file;
    }
}
