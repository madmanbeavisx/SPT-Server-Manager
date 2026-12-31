using YamlDotNet.Core;
using YamlDotNet.RepresentationModel;
using Manager.Core.Files;

namespace Manager.Core.NarcoNet;

/// <summary>Who gets a client mod.</summary>
public enum Sending
{
    Everyone,

    /// <summary>Players can turn it on and off.</summary>
    Choice,
    Never,
}

/// <summary>The three lists of paths in NarcoNet's settings.</summary>
public enum SyncList
{
    Send,
    Never,
    Headless,
}

/// <summary>A client mod: its files and folders in BepInEx/plugins and BepInEx/patchers.</summary>
/// <param name="BuiltIn">Whether every player needs it.</param>
internal sealed record SyncMod(string Name, IReadOnlyList<string> Paths, bool BuiltIn);

/// <summary>What NarcoNet's config.yaml says, and changes to it. The part about groups is in SyncConfig.Groups.cs.</summary>
/// <param name="groups">Whether the installed NarcoNet knows groups. An older one gives everyone what is for a group.</param>
internal sealed partial class SyncConfig(string text, bool groups = true)
{
    public const string Plugins = "BepInEx/plugins";
    public const string Patchers = "BepInEx/patchers";
    public const string ServerMods = "SPT_Runtime/user/mods";
    public const string OwnPlugin = Plugins + "/MadManBeavis-NarcoNet";
    public const string OwnPatcher = Patchers + "/MadManBeavis-NarcoNet";
    private const string Fika = Plugins + "/Fika";

    private static readonly string[] SyncPaths = ["syncPaths"];
    private static readonly string[] Exclusions = ["exclusions"];
    private static readonly string[] HeadlessAdd = ["profiles", "headless", "exclusions", "add"];
    private static readonly string[] HeadlessRemove = ["profiles", "headless", "exclusions", "remove"];

    // Files that must not go to players, and are therefore excluded from the start.
    private static readonly string[] Protected =
    [
        Plugins + "/sptushonka", Patchers + "/sptushonka-prepatch.dll", OwnPlugin + "/NarcoNet.dll",
        OwnPatcher + "/NarcoNet.Patcher.dll", Fika + "/Fika.Headless.dll",
    ];

    private readonly YamlLists _yaml = new(text);

    // What was read from the text, until the text changes.
    private readonly Dictionary<string[], List<SyncPattern>> _patterns = [];
    private List<Entry>? _entries;
    private string? _readFrom;

    public string Text => _yaml.Text;

    /// <summary>One entry of syncPaths.</summary>
    private sealed record Entry(YamlNode Node, string Path, bool On, bool Optional, bool Enforced, IReadOnlyList<SyncPattern> Exclusions)
    {
        public Sending Sending => Enforced || (On && !Optional) ? Sending.Everyone : Sending.Choice;

        /// <summary>Whether nothing is lost if this entry is written anew.</summary>
        public bool IsSimple => Node is YamlScalarNode || !Enforced
            && ((YamlMappingNode)Node).Children.Keys.All(key => key is YamlScalarNode { Value: "name" or "path" or "enabled" or "optional" });

        public bool Covers(string path) => IsIn(path, Path);
    }

    private static bool IsIn(string path, string folder) =>
        path.Equals(folder, StringComparison.OrdinalIgnoreCase) || path.StartsWith(folder + "/", StringComparison.OrdinalIgnoreCase);

    // ---- Reading ----

    private List<Entry> Entries()
    {
        ForgetOld();
        return _entries ??= _yaml.Items(SyncPaths).Select(Read).ToList();
    }

    private void ForgetOld()
    {
        if (ReferenceEquals(_readFrom, _yaml.Text)) return;
        _entries = null;
        _patterns.Clear();
        _readFrom = _yaml.Text;
    }

    private static Entry Read(YamlNode node)
    {
        if (node is YamlScalarNode { Value: { } plain }) return new Entry(node, SyncPattern.Trim(plain), true, false, false, []);
        if (node is not YamlMappingNode map || Value(map, "path") is not { } text) throw YamlLists.Unsafe();
        var path = SyncPattern.Trim(text);
        IReadOnlyList<YamlNode> own = map.Children.TryGetValue(new YamlScalarNode("exclusions"), out var found)
            ? found is YamlSequenceNode list ? [.. list.Children] : throw YamlLists.Unsafe()
            : [];
        // "auto" is on if the files are there.
        return new Entry(node, path, !Is(map, "enabled", "false"), Is(map, "optional", "true"), Is(map, "enforced", "true"),
            own.Select(item => Pattern(item, path)).ToList());
    }

    private static string? Value(YamlMappingNode map, string key) =>
        map.Children.TryGetValue(new YamlScalarNode(key), out var value) ? (value as YamlScalarNode)?.Value : null;

    private static bool Is(YamlMappingNode map, string key, string value) =>
        string.Equals(Value(map, key)?.Trim(), value, StringComparison.OrdinalIgnoreCase);

    private static SyncPattern Pattern(YamlNode node, string? inside = null)
    {
        if (node is not YamlScalarNode { Value: { } text }) throw YamlLists.Unsafe();
        return new SyncPattern(inside is null || IsIn(SyncPattern.Trim(text), inside) ? text : $"{inside}/{text.TrimStart('/')}");
    }

    private List<SyncPattern> Patterns(string[] list)
    {
        ForgetOld();
        if (!_patterns.TryGetValue(list, out var patterns))
            _patterns[list] = patterns = _yaml.Items(list).Select(node => Pattern(node)).ToList();
        return patterns;
    }

    private Entry? Closest(string path) => Entries().Where(entry => entry.Covers(path)).MaxBy(entry => entry.Path.Length);

    /// <summary>The exclusions for everybody that cover a path, and whether each can be taken out by naming the path.</summary>
    private IEnumerable<(SyncPattern Pattern, bool Own)> Excluding(string path) =>
        Patterns(Exclusions).Where(p => p.Covers(path)).Select(p => (p, p.Names(path)))
            .Concat(Entries().SelectMany(entry => entry.Exclusions).Where(p => p.Covers(path)).Select(p => (p, false)));

    private Sending SendingOf(string path) =>
        Excluding(path).Any() || IsForGroups(path) || Closest(path) is not { } entry ? Sending.Never : entry.Sending;

    /// <summary>Who gets a mod. Null if that differs between its files, or if several groups have it.</summary>
    public Sending? SendingOf(SyncMod mod) => GroupOf(mod) is null && mod.Paths.Any(IsGivenToGroups) ? null
        : mod.Paths.Select(SendingOf).Distinct().ToList() is [var one] ? one : null;

    /// <summary>Why this page cannot change who gets a mod, or null.</summary>
    public string? SendingLock(SyncMod mod)
    {
        if (mod.BuiltIn) return "Every player needs it.";
        foreach (var path in mod.Paths)
        {
            if (Excluding(path).FirstOrDefault(e => !e.Own).Pattern is { } pattern) return $"“{pattern.Text}” under Never send holds it back.";
            if (ForGroups(path).FirstOrDefault(only => !only.Pattern.Names(path)) is { Pattern: { } wide } only)
                return $"“{wide.Text}” for the group {only.Group} covers it. Use Edit files for it.";
            if (Entries().Any(entry => entry.Path.Equals(path, StringComparison.OrdinalIgnoreCase) && !entry.IsSimple))
                return "It has more settings in config.yaml. Use Edit files for it.";
        }
        return null;
    }

    private bool IsOnHeadless(string path)
    {
        if (Closest(path) is null || IsForGroups(path)) return false;
        var taken = Patterns(HeadlessRemove);
        return !Excluding(path).Any(e => !taken.Any(t => t.Text.Trim().Equals(e.Pattern.Text.Trim(), StringComparison.OrdinalIgnoreCase)))
            && !Patterns(HeadlessAdd).Any(p => p.Covers(path));
    }

    public bool IsOnHeadless(SyncMod mod) => mod.Paths.All(IsOnHeadless);

    /// <summary>Why this page cannot change whether headless clients get a mod, or null.</summary>
    public string? HeadlessLock(SyncMod mod)
    {
        if (mod.BuiltIn) return "Headless clients need it.";
        var pattern = mod.Paths.SelectMany(path => Patterns(HeadlessAdd).Where(p => p.Covers(path) && !p.Names(path))).FirstOrDefault();
        if (pattern is not null) return $"“{pattern.Text}” under Not on headless holds it back.";
        if (GroupOf(mod) is { } group) return $"Only {group} gets it.";
        // What is held back from everybody can only be given to headless clients by hand.
        return !IsOnHeadless(mod) && SendingOf(mod) is null or Sending.Never ? "It is not sent." : null;
    }

    /// <summary>The entries of a list, without those that the list of mods shows. A lock says why one must stay.</summary>
    public IEnumerable<(string Path, string? Note, string? Lock)> Entries(SyncList list, IReadOnlyList<SyncMod> mods)
    {
        var shown = mods.SelectMany(mod => mod.Paths).ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (list == SyncList.Send)
            return Entries().Where(entry => !shown.Contains(entry.Path)).Select(entry => (entry.Path,
                entry.Sending == Sending.Everyone ? null : entry.On ? "players choose, on at first" : "players choose, off at first",
                IsCatchAll(entry.Path) ? "all client mods" : null));

        var own = Patterns(list == SyncList.Never ? Exclusions : HeadlessAdd)
            .Where(p => !shown.Contains(p.Path))
            .DistinctBy(p => p.Path, StringComparer.OrdinalIgnoreCase)
            .Select(p => (p.Text, (string?)null, Protected.Any(p.Covers) ? "needed by SPT, Fika or NarcoNet" : null));
        return list == SyncList.Headless ? own
            : own.Concat(Entries().SelectMany(e => e.Exclusions.Select(p => (p.Text, (string?)null, (string?)$"set for {e.Path}"))));
    }

    private static bool IsCatchAll(string path) => path.Equals(Plugins, StringComparison.OrdinalIgnoreCase)
        || path.Equals(Patchers, StringComparison.OrdinalIgnoreCase);

    // ---- Changing ----

    public void SetSending(SyncMod mod, Sending sending)
    {
        if (SendingLock(mod) is { } reason) throw new FileRefusedException($"{mod.Name}: {reason}");
        foreach (var path in mod.Paths)
        {
            TakeFromGroups(path);
            if (SendingOf(path) == sending) continue;
            RemoveNamed(Exclusions, path);
            foreach (var entry in Entries().Where(e => e.Path.Equals(path, StringComparison.OrdinalIgnoreCase)))
                RemoveEntry(entry.Path);
            if (sending == Sending.Never) _yaml.Add(Exclusions, YamlLists.Quoted(path));
            else if (sending == Sending.Choice) _yaml.Add(SyncPaths, new YamlMappingNode(
                "name", YamlLists.Quoted(mod.Name), "path", YamlLists.Quoted(path), "enabled", "true", "optional", "true"));
            else if (SendingOf(path) != Sending.Everyone) _yaml.Add(SyncPaths, YamlLists.Quoted(path));
            if (SendingOf(path) != sending) throw YamlLists.Unsafe();
        }
    }

    public void SetHeadless(SyncMod mod, bool on)
    {
        if (HeadlessLock(mod) is { } reason) throw new FileRefusedException($"{mod.Name}: {reason}");
        foreach (var path in mod.Paths.Where(path => IsOnHeadless(path) != on))
        {
            if (on) RemoveNamed(HeadlessAdd, path);
            else _yaml.Add(HeadlessAdd, YamlLists.Quoted(path));
            if (IsOnHeadless(path) != on) throw YamlLists.Unsafe();
        }
    }

    public void Add(SyncList list, string path)
    {
        path = path.Trim().Replace('\\', '/');
        if (list == SyncList.Send) AddSent(SyncPattern.Trim(path));
        else AddExcluded(list == SyncList.Never ? Exclusions : HeadlessAdd, path);
    }

    private void AddSent(string path)
    {
        CheckForm(path);
        // Players lose what is in a sent folder and not on the server, so SPT's and BepInEx's own folders are not sent.
        var parts = path.Split('/').Length;
        var allowed = IsIn(path, "BepInEx") && parts > 2 && !IsIn(path, "BepInEx/core") || IsIn(path, ServerMods) && parts > 3;
        if (path.Contains('*') || !allowed)
            throw new FileRefusedException("Choose a file or folder inside BepInEx/plugins, patchers or config, or one server mod.");
        if (Protected.Any(p => IsIn(p, path) || IsIn(path, p)) && !IsIn(path, Fika))
            throw new FileRefusedException($"{path} belongs to SPT or NarcoNet and must not be sent.");
        if (Entries().Any(entry => entry.Path.Equals(path, StringComparison.OrdinalIgnoreCase)))
            throw new FileRefusedException($"{path} is already in the list.");
        if (Excluding(path).FirstOrDefault().Pattern is { } pattern)
            throw new FileRefusedException($"“{pattern.Text}” under Never send covers {path}. Remove that first.");
        if (ForGroups(path).FirstOrDefault() is { Group: { } group })
            throw new FileRefusedException($"{path} is only for the group {group}. Change that first.");
        if (SendingOf(path) == Sending.Everyone) throw new FileRefusedException($"{path} is already sent, with {Closest(path)!.Path}.");
        _yaml.Add(SyncPaths, YamlLists.Quoted(path));
    }

    private void AddExcluded(string[] list, string text)
    {
        CheckForm(text);
        var pattern = new SyncPattern(text);
        if (pattern.Covers(Fika) || pattern.Covers(Fika + "/Fika.Core.dll")) throw new FileRefusedException($"“{text}” would hold back Fika, which everyone needs.");
        // NarcoNet does not start if the same path is sent and held back. Headless clients may get less than others.
        if (list == Exclusions && Entries().FirstOrDefault(entry => pattern.Covers(entry.Path)) is { } entry)
            throw new FileRefusedException($"“{text}” would hold back {entry.Path}, which is set to be sent. Change that first.");
        if (Patterns(list).Any(p => p.Names(pattern.Path))) throw new FileRefusedException($"“{text}” is already in the list.");
        _yaml.Add(list, YamlLists.Quoted(text));
    }

    /// <summary>NarcoNet does not start with such paths, or takes them for something else.</summary>
    private static void CheckForm(string path)
    {
        if (path.Length is 0 or > 300 || path.Any(char.IsControl) || path.StartsWith('/') || path.Contains('?')
            || path.Length > 1 && path[1] == ':' || path.Split('/').Any(part => part is ".." or "."))
            throw new FileRefusedException("Write the path from the game's folder on, such as BepInEx/plugins/SomeMod. * and ** work as wildcards.");
    }

    public void Remove(SyncList list, string path, IReadOnlyList<SyncMod> mods)
    {
        var entry = Entries(list, mods).FirstOrDefault(e => e.Path == path);
        if (entry.Path is null) throw new FileChangedException();
        if (entry.Lock is not null) throw new FileRefusedException($"“{path}” cannot be removed here: {entry.Lock}.");
        if (list == SyncList.Send) RemoveEntry(path);
        else RemoveNamed(list == SyncList.Never ? Exclusions : HeadlessAdd, SyncPattern.Trim(path));
    }

    // Each removal reads the text again, so the entry has to be looked up again too.
    private void RemoveEntry(string path)
    {
        while (Entries().FirstOrDefault(e => e.Path.Equals(path, StringComparison.OrdinalIgnoreCase)) is { } entry)
            _yaml.Remove(SyncPaths, entry.Node);
    }

    private void RemoveNamed(string[] list, string path)
    {
        while (_yaml.Items(list).FirstOrDefault(node => Pattern(node).Names(path)) is { } node) _yaml.Remove(list, node);
    }
}
