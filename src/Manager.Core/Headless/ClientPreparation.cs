using System.Text;
using System.Text.Json.Nodes;
using Manager.Core.ClientSettings;
using Manager.Core.Files;
using Manager.Core.Mods;
using Manager.Core.NarcoNet;
using Manager.Core.Packs;
using Manager.Core.Server;
using ServerSettings.Shared;

namespace Manager.Core.Headless;

/// <summary>
/// Gives a client the same client mods and settings that players get, and what is chosen for the client itself. It runs
/// the bots of its raids, so the mods' settings count there most of all.
/// </summary>
public sealed class ClientPreparation(ManagerPaths paths, ClientSettingsStore settings, SyncSettings sync)
{
    private const string Plugins = "BepInEx/plugins", Patchers = "BepInEx/patchers", Config = "BepInEx/config";

    /// <summary>To be done before every start, while the client is off.</summary>
    /// <param name="skip">The mods that headless clients do not get.</param>
    /// <param name="pluginFile">Fika's plugin for headless clients.</param>
    public void Prepare(HeadlessClient client, ClientFolder folder, IReadOnlyList<InstalledMod> mods, IReadOnlyCollection<int> skip, string pluginFile)
    {
        try
        {
            var chosen = settings.All();
            var (programs, starts) = Files(folder, mods, skip, pluginFile, chosen);
            Mirror(folder.Folder, programs);
            WriteSettings(client, folder.Folder, starts, chosen);
        }
        catch (FileRefusedException e)
        {
            throw new HeadlessRefusedException(e.Message);
        }
    }

    /// <returns>What must be in plugins and patchers, and the settings files that a client starts with.</returns>
    private (Dictionary<string, string> Programs, Dictionary<string, string> Starts) Files(ClientFolder folder,
        IReadOnlyList<InstalledMod> mods, IReadOnlyCollection<int> skip, string pluginFile, IReadOnlyList<ClientFileState> chosen)
    {
        var programs = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var starts = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var part in new[] { Plugins, Patchers }.Select(name => Path.Combine(folder.Base, name)).Where(Directory.Exists))
            foreach (var file in Directory.EnumerateFiles(part, "*", SearchOption.AllDirectories))
                programs[Path.GetRelativePath(folder.Base, file).Replace('\\', '/')] = file;

        var isSent = sync.ForHeadless();
        foreach (var mod in mods.Where(mod => mod.BuiltIn || !skip.Contains(mod.ModId)))
            foreach (var file in mod.ClientFiles)
                ClientFileSource.Use(paths, mod, file.Path, (source, parts) =>
                {
                    var path = string.Join('/', parts);
                    if (IsProgram(path) && !IsNarcoNets(path) && (mod.BuiltIn || isSent(path))) programs[path] = source;
                    else if (IsIn(path, Config)) starts[path] = source;
                });

        foreach (var file in chosen.Where(file => file is { Whole: true, File: not NarcoNet.FileRule.Own } && IsProgram(file.Path)))
            programs[file.Path] = settings.FileOf(file.Path);
        programs[$"{Plugins}/Fika/Fika.Headless.dll"] = pluginFile;
        return (programs, starts);
    }

    /// <summary>Makes plugins and patchers hold these files and nothing else. Only what differs is written.</summary>
    private static void Mirror(string root, Dictionary<string, string> wanted)
    {
        foreach (var name in new[] { Plugins, Patchers })
        {
            var folder = Path.Combine(root, name);
            if (LinkSafeFiles.IsLink(folder)) LinkSafeFiles.Delete(folder);
            Directory.CreateDirectory(folder);
            RemoveOthers(folder, name, wanted);
        }
        foreach (var (path, source) in wanted) CopyIfNew(source, Path.Combine(root, path));
    }

    private static void RemoveOthers(string folder, string path, Dictionary<string, string> wanted)
    {
        foreach (var entry in Directory.GetFileSystemEntries(folder))
        {
            var name = $"{path}/{Path.GetFileName(entry)}";
            if (LinkSafeFiles.IsLink(entry) || File.Exists(entry) && !wanted.ContainsKey(name)) LinkSafeFiles.Delete(entry);
            else if (Directory.Exists(entry))
            {
                if (wanted.ContainsKey(name)) LinkSafeFiles.Delete(entry); // A file belongs there now.
                else
                {
                    RemoveOthers(entry, name, wanted);
                    if (!Directory.EnumerateFileSystemEntries(entry).Any()) Directory.Delete(entry);
                }
            }
        }
    }

    private static void CopyIfNew(string source, string target)
    {
        var (from, to) = (new FileInfo(source), new FileInfo(target));
        if (to.Exists && to.Length == from.Length && to.LastWriteTimeUtc == from.LastWriteTimeUtc) return;
        Directory.CreateDirectory(to.DirectoryName!);
        File.Copy(source, target, overwrite: true); // Keeps the time.
    }

    private void WriteSettings(HeadlessClient client, string root, Dictionary<string, string> starts, IReadOnlyList<ClientFileState> chosen)
    {
        var config = Path.Combine(root, Config);
        if (LinkSafeFiles.IsLink(config)) LinkSafeFiles.Delete(config);
        Directory.CreateDirectory(config);

        foreach (var (path, source) in starts) if (!Path.Exists(Target(path))) File.Copy(source, Target(path));
        foreach (var file in chosen.Where(file => file.Whole && file.File != NarcoNet.FileRule.Own && IsIn(file.Path, Config)))
            if (file.File == NarcoNet.FileRule.Always || !Path.Exists(Target(file.Path))) File.Copy(settings.FileOf(file.Path), Target(file.Path), overwrite: true);
        foreach (var file in SettingRules.Of(chosen).Settings.GroupBy(rule => rule.File))
            Set(Target($"{Config}/{file.Key}"), file.Select(rule => (rule.Section, rule.Key, rule.Value)));

        // Last, so that nothing above changes the client's own port.
        var own = client.Settings;
        Set(Target($"{Config}/com.fika.headless.cfg"),
            [("Headless", "Update Rate", $"{own.UpdateRate}"), ("Headless", "RAM Clean Interval", $"{own.CleanMinutes}"), ("Headless", "Bot sleeping", own.BotSleeping ? "true" : "false")]);
        Set(Target($"{Config}/com.fika.core.cfg"), [("Network", "Force IP", own.Address), ("Network", "UDP Port", $"{own.Port}")]);
        Set(Target($"{Config}/BepInEx.cfg"), [("Logging.Console", "Enabled", "false")]); // Without a window the console can keep the game from starting.
        SkipIntro(Target("SPT_Runtime/user/sptRegistry/registry.json"));

        // The client's mods can write to its folder, so a link there is taken away and not followed.
        string Target(string path)
        {
            var parts = path.Split('/');
            if (LinkSafeFiles.FirstLink(root, parts) is >= 0 and var at) LinkSafeFiles.Delete(LinkSafeFiles.Join(root, parts.Take(at + 1)));
            var target = LinkSafeFiles.Join(root, parts);
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            return target;
        }
    }

    private static void Set(string file, IEnumerable<(string Section, string Key, string Value)> values)
    {
        var old = File.Exists(file) ? File.ReadAllText(file) : "";
        var text = values.Aggregate(old, (now, value) => new CfgText(now).With(value.Section, value.Key, value.Value));
        if (text != old) ConfigFiles.Replace(file, Encoding.UTF8.GetBytes(text));
    }

    /// <summary>The intro of a season would wait for a click.</summary>
    private static void SkipIntro(string file)
    {
        ConfigFiles.Read(file, out var json);
        var registry = json as JsonObject ?? [];
        registry["seasons_intro_shown"] = 1;
        ConfigFiles.Write(file, registry);
    }

    private static bool IsProgram(string path) => IsIn(path, Plugins) || IsIn(path, Patchers);

    /// <summary>The panel keeps the client's files up to date itself.</summary>
    private static bool IsNarcoNets(string path) => IsIn(path, SyncConfig.OwnPlugin) || IsIn(path, SyncConfig.OwnPatcher);

    private static bool IsIn(string path, string folder) => path.StartsWith(folder + "/", StringComparison.OrdinalIgnoreCase);
}
