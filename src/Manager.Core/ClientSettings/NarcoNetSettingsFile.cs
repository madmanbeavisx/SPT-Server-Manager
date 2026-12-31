using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Manager.Core.Files;
using Manager.Core.Mods;
using Manager.Core.NarcoNet;
using Manager.Core.Server;
using static Manager.Core.Mods.LinkSafeFiles;
using FileRule = Manager.Core.NarcoNet.FileRule;

namespace Manager.Core.ClientSettings;

/// <summary>Whether NarcoNet gets the choices from the manager.</summary>
public enum NarcoNetFileState
{
    /// <summary>There is no NarcoNet, or one that cannot do this, or it has not run yet.</summary>
    NotPossible,

    /// <summary>It could, but there is no settings.yaml yet.</summary>
    NotWritten,

    /// <summary>settings.yaml is as the manager wrote it.</summary>
    Ours,

    /// <summary>Somebody else wrote or changed it. It is left alone.</summary>
    Blocked,
}

/// <summary>
/// Keeps NarcoNet's settings.yaml the same as what is chosen here (Observer). It belongs to the manager. A file that was
/// written or changed by hand is never touched without a yes. Rules for whole files go into NarcoNet's config.yaml.
/// </summary>
public sealed class NarcoNetSettingsFile(
    ClientSettingsStore store, SyncSettings sync, SyncConfigFile config, ManagerPaths paths) : IModsChanged
{
    private const string Name = "settings.yaml";

    private readonly Lock _lock = new();

    /// <param name="Now">The hash of the text that was written last.</param>
    /// <param name="Before">Of the one before. The file can still be that one if the manager was cut off.</param>
    /// <param name="Files">What config.yaml was last told about each whole file.</param>
    private sealed record Written(string Now, string? Before, IReadOnlyDictionary<string, string>? Files = null);

    private string HashFile => Path.Combine(paths.ClientSettings, "narconet.json");

    /// <summary>What config.yaml says about whole files.</summary>
    public SyncConfigFile Config => config;

    /// <summary>Looks at the files each time.</summary>
    public NarcoNetFileState State
    {
        get
        {
            if (Find() is not { } file) return NarcoNetFileState.NotPossible;
            if (!ConfigFiles.Exists(file)) return NarcoNetFileState.NotWritten;
            if (IsLink(file) || IsSpecial(file) || !File.Exists(file)) return NarcoNetFileState.Blocked;
            var hash = HashOf(File.ReadAllBytes(file));
            return ReadWritten() is { } known && (known.Now == hash || known.Before == hash) ? NarcoNetFileState.Ours : NarcoNetFileState.Blocked;
        }
    }

    public void ModsChanged(IReadOnlyList<InstalledMod> mods)
    {
        lock (_lock)
            if (State is NarcoNetFileState.NotWritten or NarcoNetFileState.Ours) Write(evenIfNothing: false);
    }

    /// <summary>Puts the choices in place of a file written by hand.</summary>
    /// <returns>Where the old file is kept, beside the manager's own files. It may hold values that not everyone may see.</returns>
    public string? ReplaceHandWritten()
    {
        lock (_lock)
        {
            if (State != NarcoNetFileState.Blocked) return null;
            var file = Find()!;
            if (IsLink(file) || IsSpecial(file) || !File.Exists(file)) throw new FileRefusedException("NarcoNet's settings.yaml is not a normal file. Remove it by hand.");
            var kept = Enumerable.Range(1, int.MaxValue).Select(i => Path.Combine(paths.ClientSettings, i == 1 ? "settings.before.yaml" : $"settings.before-{i}.yaml"))
                .First(name => !ConfigFiles.Exists(name));
            Directory.CreateDirectory(paths.ClientSettings);
            ConfigFiles.Replace(kept, File.ReadAllBytes(file));
            Write(evenIfNothing: true);
            return kept;
        }
    }

    /// <summary>What config.yaml has to say about a file. Groups that are not in it are left out.</summary>
    private static SetFileRules Wanted(ClientFileState file, IReadOnlyCollection<string> groups) => new(file.Path, new(file.File, file.FileRound),
        groups.Select(group => (Name: group, Part: file.For(group))).Where(group => group.Part?.File is not null)
            .ToDictionary(group => group.Name, group => new FileSending(group.Part!.File!.Value, group.Part.FileRound)));

    private static bool IsSent(SetFileRules rules) =>
        rules.Everyone.Rule != FileRule.Own || rules.Groups.Values.Any(sending => sending.Rule != FileRule.Own);

    // Whether two are the same. Only this class reads it.
    private static string Told(SetFileRules rules) => string.Join(' ', rules.Groups.OrderBy(group => group.Key, StringComparer.OrdinalIgnoreCase)
        .Select(group => $"{group.Key}:{group.Value.Rule}:{group.Value.Round}").Prepend($"{rules.Everyone.Rule}:{rules.Everyone.Round}"));

    private void Write(bool evenIfNothing)
    {
        var file = Find()!;
        var isFirst = State != NarcoNetFileState.Ours;
        var (all, groups) = (store.All(), config.Groups());
        var text = NarcoNetRules.Of(all, groups, store.Server);
        var rules = all.Where(state => state.Whole).Select(state => Wanted(state, groups)).Where(IsSent).ToDictionary(rule => rule.Path, StringComparer.OrdinalIgnoreCase);
        if (isFirst && text is null && rules.Count == 0 && !evenIfNothing) return;

        var told = new Dictionary<string, string>(ReadWritten()?.Files ?? new Dictionary<string, string>(), StringComparer.OrdinalIgnoreCase);
        var refused = Tell(rules, told, isFirst);
        var content = Encoding.UTF8.GetBytes(text ?? NarcoNetRules.Nothing(store.Server));
        var before = ConfigFiles.Exists(file) ? HashOf(File.ReadAllBytes(file)) : null;
        ConfigFiles.Replace(HashFile, JsonSerializer.SerializeToUtf8Bytes(new Written(HashOf(content), before, told)));
        if (HashOf(content) != before) ConfigFiles.Replace(file, content);
        if (refused.Count > 0) throw new FileRefusedException(string.Join(' ', refused.Distinct()));
    }

    /// <summary>Makes config.yaml say the same about whole files as the choices.</summary>
    /// <returns>Why some of it did not work.</returns>
    private List<string> Tell(Dictionary<string, SetFileRules> rules, Dictionary<string, string> told, bool isFirst)
    {
        var forgotten = told.Keys.Where(path => !rules.ContainsKey(path))
            .Select(path => new SetFileRules(path, new(FileRule.Own), new Dictionary<string, FileSending>()));
        var changes = rules.Values.Where(rule => isFirst || told.GetValueOrDefault(rule.Path) != Told(rule)).Concat(forgotten).ToList();

        // Before settings.yaml is there, as with it players stop getting anything the old way. So it is all or nothing.
        if (isFirst)
        {
            config.Change(changes, Path.Combine(paths.ClientSettings, "config.before.yaml"));
            changes.ForEach(Remember);
            return [];
        }

        var refused = new List<string>();
        foreach (var change in changes)
            try
            {
                config.Change([change]);
                Remember(change);
            }
            catch (FileRefusedException e)
            {
                refused.Add(e.Message);
            }
        return refused;

        void Remember(SetFileRules change)
        {
            if (IsSent(change)) told[change.Path] = Told(change);
            else told.Remove(change.Path);
        }
    }

    private string? Find()
    {
        if (sync.Find() is not { HasGroups: true } install) return null;
        return Path.Combine(paths.UserMods, install.Folder, Name);
    }

    private Written? ReadWritten()
    {
        try
        {
            return File.Exists(HashFile) ? JsonSerializer.Deserialize<Written>(File.ReadAllBytes(HashFile)) : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static string HashOf(byte[] content) => Convert.ToHexStringLower(SHA256.HashData(content));
}
