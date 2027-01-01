using System.Diagnostics;
using Manager.Core.Archives;
using Manager.Core.Files;
using Manager.Core.Mods;
using static Manager.Core.Mods.LinkSafeFiles;

namespace Manager.Core.NarcoNet;

/// <param name="Id">Names the mod in a change.</param>
/// <param name="Sending">Null if only some of its files are sent.</param>
/// <param name="SendingLock">Why this cannot be changed here, or null.</param>
/// <param name="Group">The one group that gets it, or null.</param>
public sealed record SyncModView(
    string Id, string Name, IReadOnlyList<string> Paths, Sending? Sending, string? SendingLock, bool Headless, string? HeadlessLock,
    string? Group = null);

/// <param name="Lock">Why it cannot be removed here, or null.</param>
public sealed record SyncEntryView(string Path, string? Note, string? Lock);

public sealed record SyncView(
    IReadOnlyList<SyncModView> Mods, IReadOnlyList<SyncEntryView> Send, IReadOnlyList<SyncEntryView> Never,
    IReadOnlyList<SyncEntryView> Headless, IReadOnlyList<SyncGroup> Groups);

public sealed record SyncFile(string Name, string Path, bool Folder);

/// <summary>Where NarcoNet is and what its settings are called. A null file means that there are none yet.</summary>
/// <param name="Version">Null if it cannot be read.</param>
public sealed record SyncInstall(string Folder, string? ConfigFile, Version? Version = null)
{
    /// <summary>The first version with groups, settings and F12 choices.</summary>
    public static readonly Version WithGroups = new(2, 2, 0);

    public bool HasGroups => ConfigFile == "config.yaml" && Version >= WithGroups;
}

/// <summary>One change to NarcoNet's settings (Command).</summary>
public abstract record SyncChange
{
    internal abstract void Apply(SyncConfig config, IReadOnlyList<SyncMod> mods);

    private protected static SyncMod Find(IReadOnlyList<SyncMod> mods, string id) =>
        mods.FirstOrDefault(mod => mod.Paths[0] == id) ?? throw new FileRefusedException("This mod is not installed any more.");
}

/// <param name="Group">Gives the mod to this group alone, and to everyone in it.</param>
public sealed record SetSending(string Mod, Sending Sending, string? Group = null) : SyncChange
{
    internal override void Apply(SyncConfig config, IReadOnlyList<SyncMod> mods) => config.SetSending(Find(mods, Mod), Sending, Group);
}

public sealed record SetHeadless(string Mod, bool On) : SyncChange
{
    internal override void Apply(SyncConfig config, IReadOnlyList<SyncMod> mods) => config.SetHeadless(Find(mods, Mod), On);
}

public sealed record AddPaths(SyncList List, IReadOnlyList<string> Paths) : SyncChange
{
    internal override void Apply(SyncConfig config, IReadOnlyList<SyncMod> mods)
    {
        foreach (var path in Paths) config.Add(List, path);
    }
}

public sealed record RemovePath(SyncList List, string Path) : SyncChange
{
    internal override void Apply(SyncConfig config, IReadOnlyList<SyncMod> mods) => config.Remove(List, Path, mods);
}

/// <summary>
/// NarcoNet's settings in terms of the installed mods. This only reads files and works on texts. The text of
/// config.yaml is read and saved by the <see cref="FileEditor"/>.
/// </summary>
public sealed class SyncSettings(ManagerPaths paths, IModStore store)
{
    private const string ServerDll = "NarcoNet.Server.dll";
    private const string BepInEx = "BepInEx";
    private const int MostFiles = 2000;

    // In the order in which NarcoNet looks for them.
    private static readonly string[] ConfigNames = ["config.yaml", "config.yml", "config.jsonc", "config.json"];

    /// <summary>Where NarcoNet is installed, or null.</summary>
    public SyncInstall? Find()
    {
        if (IsLink(paths.UserMods) || !Directory.Exists(paths.UserMods)) return null;
        var folder = Directory.GetDirectories(paths.UserMods).Order(StringComparer.Ordinal)
            .FirstOrDefault(folder => !IsLink(folder) && File.Exists(Path.Combine(folder, ServerDll)));
        return folder is null ? null
            : new SyncInstall(Path.GetFileName(folder), ConfigNames.FirstOrDefault(name => File.Exists(Path.Combine(folder, name))),
                VersionOf(Path.Combine(folder, ServerDll)));
    }

    // The file version is always 1.0.0.0. The product version has the commit after a "+".
    private static Version? VersionOf(string dll) =>
        Version.TryParse(FileVersionInfo.GetVersionInfo(dll).ProductVersion?.Split('+', '-')[0], out var version) ? version : null;

    /// <param name="groups">Whether the installed NarcoNet knows groups.</param>
    public SyncView View(string text, bool groups = true)
    {
        var config = new SyncConfig(text, groups);
        var mods = Mods();
        return new SyncView(
            mods.Select(mod => new SyncModView(mod.Paths[0], mod.Name, mod.Paths,
                config.SendingOf(mod), config.SendingLock(mod), config.IsOnHeadless(mod), config.HeadlessLock(mod), config.GroupOf(mod))).ToList(),
            Entries(SyncList.Send), Entries(SyncList.Never), Entries(SyncList.Headless), config.Groups());

        List<SyncEntryView> Entries(SyncList list) =>
            config.Entries(list, mods).Select(entry => new SyncEntryView(entry.Path, entry.Note, entry.Lock)).ToList();
    }

    /// <summary>Whether every player gets the file with this path, by the given settings.</summary>
    public static bool IsSent(string text, string path, bool groups = true) =>
        new SyncConfig(text, groups).SendingOf(new SyncMod(path, [path], false)) == Sending.Everyone;

    /// <summary>Which files headless clients get by NarcoNet's settings. All of them if there are none.</summary>
    public Func<string, bool> ForHeadless()
    {
        if (Find() is not { ConfigFile: { } name } install || !name.EndsWith("ml", StringComparison.Ordinal)) return _ => true;
        var file = Path.Combine(paths.UserMods, install.Folder, name);
        if (IsLink(file) || IsSpecial(file)) throw new FileRefusedException("NarcoNet's settings are not a normal file.");
        return new SyncConfig(EditableText.Decode(File.ReadAllBytes(file)), install.HasGroups).IsOnHeadless;
    }

    /// <summary>The text with the change made.</summary>
    public string Change(string text, SyncChange change)
    {
        if (change is AddPaths { List: SyncList.Send } add && add.Paths.FirstOrDefault(path => Locate(path) is null) is { } missing)
            throw new FileRefusedException($"{missing} is not on the server.");
        if (change is SetFileRules { Everyone.Rule: FileRule.Own } file && file.Groups.Values.Any(sending => sending.Rule != FileRule.Own)
            && !file.Path.StartsWith("BepInEx/config/", StringComparison.OrdinalIgnoreCase) && Bringing(file.Path) is { } mod)
            throw new FileRefusedException($"{file.Path} comes with {mod}, so everyone gets it. First choose “Always match” or “First time only” for everyone.");
        var config = new SyncConfig(text);
        change.Apply(config, Mods());
        return config.Text;
    }

    /// <summary>
    /// The files that NarcoNet can send: what is in <paramref name="path"/>, or the places to start from if it is empty.
    /// Only names are given out.
    /// </summary>
    public IReadOnlyList<SyncFile> Browse(string path)
    {
        if (path.Length == 0)
            return new[] { BepInEx, SyncConfig.ServerMods }.Where(start => Directory.Exists(Locate(start)))
                .Select(start => new SyncFile(start, start, true)).ToList();

        if (Locate(path) is not { } folder || !Directory.Exists(folder)) throw new FileRefusedException("This folder does not exist any more.");
        path = SyncPattern.Trim(path);
        return Directory.GetFileSystemEntries(folder)
            .Where(entry => !IsLink(entry) && !IsSpecial(entry))
            .Select(entry => (Name: Path.GetFileName(entry), Folder: Directory.Exists(entry)))
            .OrderByDescending(entry => entry.Folder).ThenBy(entry => entry.Name, StringComparer.OrdinalIgnoreCase)
            .Take(MostFiles)
            .Select(entry => new SyncFile(entry.Name, $"{path}/{entry.Name}", entry.Folder))
            .ToList();
    }

    /// <summary>Where a path from the settings is on this server. Null if it is not there or not for players.</summary>
    private string? Locate(string path)
    {
        string[] parts;
        try
        {
            parts = ArchivePaths.Split(path);
        }
        catch (ModRefusedException)
        {
            return null;
        }
        var start = SyncConfig.ServerMods.Split('/');
        var (root, names) = parts[0] == BepInEx ? (paths.ServedClient, parts[1..])
            : parts.Take(start.Length).SequenceEqual(start) ? (paths.UserMods, parts[start.Length..])
            : (null, []);
        if (root is null || IsLink(root) || FirstLink(root, names) >= 0) return null;
        var full = Join(root, names);
        return Path.Exists(full) && !IsSpecial(full) ? full : null;
    }

    private string? Bringing(string file) => store.Load()
        .FirstOrDefault(mod => mod.ClientFiles.Any(own => own.Path.Equals(file, StringComparison.OrdinalIgnoreCase)))?.Name;

    /// <summary>The installed client mods. Mods that have a file or folder in common are one, as they are sent together.</summary>
    private List<SyncMod> Mods()
    {
        var groups = new List<(List<InstalledMod> Mods, List<string> Paths)>();
        foreach (var mod in store.Load())
        {
            var own = mod.ClientFiles.Select(file => Top(file.Path)).OfType<string>().Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            if (own.Count == 0) continue;
            var shared = groups.Where(group => group.Paths.Intersect(own, StringComparer.OrdinalIgnoreCase).Any()).ToList();
            groups.RemoveAll(shared.Contains);
            groups.Add(([.. shared.SelectMany(group => group.Mods), mod],
                shared.SelectMany(group => group.Paths).Concat(own).Distinct(StringComparer.OrdinalIgnoreCase).ToList()));
        }
        return groups
            .Where(group => !group.Paths.Contains(SyncConfig.OwnPlugin, StringComparer.OrdinalIgnoreCase)) // It looks after itself.
            .Select(group => new SyncMod(string.Join(" + ", group.Mods.Select(mod => mod.Name).Distinct()),
                group.Paths.Order(StringComparer.OrdinalIgnoreCase).ToList(), group.Mods.Any(mod => mod.BuiltIn)))
            .OrderBy(mod => mod.Name, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    /// <summary>The file or folder in BepInEx/plugins or patchers that a client file belongs to.</summary>
    private string? Top(string file)
    {
        var parts = file.Split('/');
        if (parts.Length < 3 || !parts[0].Equals(BepInEx, StringComparison.OrdinalIgnoreCase)) return null;
        var kind = parts[1].ToLowerInvariant();
        if (kind is not ("plugins" or "patchers")) return null;
        // Spelled as NarcoNet finds it on the disk.
        var name = paths.ServedClient is { } served ? LinkSafeFiles.Find(Path.Combine(served, kind), parts[2]) : null;
        return $"{BepInEx}/{kind}/{name ?? parts[2]}";
    }
}
