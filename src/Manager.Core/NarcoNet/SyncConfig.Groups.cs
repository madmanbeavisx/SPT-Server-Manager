using System.Text.RegularExpressions;
using Manager.Core.Files;
using YamlDotNet.RepresentationModel;

namespace Manager.Core.NarcoNet;

/// <summary>
/// Groups in NarcoNet's config.yaml: a profile with "fikaAdmins" or "members" is a group, and what is under "only" goes
/// to nobody else. A file that is sent as a whole can differ between groups.
/// </summary>
internal sealed partial class SyncConfig
{
    private const string Profiles = "profiles", Admins = "fikaAdmins", Members = "members", Only = "only";
    private const string Config = "BepInEx/config";
    private const int LongestName = 40;

    // Names with a meaning in NarcoNet's files. YAML reads "null" as no name at all.
    private static readonly string[] Reserved = ["default", "everyone", "headless", "takesOver", "null"];

    // Without these NarcoNet, Fika or SPT's own part in the game would be missing. NarcoNet refuses them too.
    private static readonly string[] NeededByEveryone =
    [
        Plugins, Patchers, Fika, Fika + "/Fika.Core.dll", OwnPlugin, OwnPatcher, OwnPlugin + "/NarcoNet.dll",
        OwnPatcher + "/NarcoNet.Patcher.dll", Plugins + "/sptushonka", Patchers + "/sptushonka-prepatch.dll",
    ];

    private static readonly string[] OwnFolders = [OwnPlugin, OwnPatcher, Plugins + "/sptushonka"];

    private static readonly string[] FirstTime = ["firstTime"];

    private sealed record FirstTimeEntry(YamlNode Node, SyncPattern Pattern, int Round);

    [GeneratedRegex(@"^[0-9a-fA-F]{24}\z")]
    private static partial Regex ProfileId();

    private static string[] Of(string group, params string[] keys) => [Profiles, group, .. keys];

    // ---- Reading ----

    public IReadOnlyList<SyncGroup> Groups() => !groups ? [] : ProfileNames()
        .Select(name => new SyncGroup(name, IsForAdmins(name), Strings(Of(name, Members)), Strings(Of(name, Only))))
        .Where(group => group.FikaAdmins || group.Members.Count > 0)
        .ToList();

    private IReadOnlyList<string> ProfileNames() => _yaml.Names(Profiles);

    private bool IsForAdmins(string profile) => bool.TryParse(_yaml.Value(Of(profile, Admins)), out var on) && on;

    private List<string> Strings(string[] list) =>
        _yaml.Items(list).Select(node => (node as YamlScalarNode)?.Value?.Trim() ?? throw YamlLists.Unsafe()).ToList();

    private SyncGroup Group(string name) => Groups().FirstOrDefault(group => group.Name.Equals(name, StringComparison.OrdinalIgnoreCase))
        ?? throw new FileRefusedException($"There is no group {name} any more.");

    private bool Covers(string[] list, string path) => _yaml.Items(list).Any(node => Pattern(node).Covers(path));

    /// <summary>What keeps a path for groups alone.</summary>
    private List<(string Group, SyncPattern Pattern)> ForGroups(string path) => !groups ? [] : ProfileNames()
        .SelectMany(name => _yaml.Items(Of(name, Only)).Select(node => (name, Pattern(node))))
        .Where(only => only.Item2.Covers(path)).ToList();

    /// <summary>Whether a file belongs to groups alone. False for files that no group names.</summary>
    public bool IsForGroups(string path) => ForGroups(path).Count > 0;

    // Whether groups really get it.
    private bool IsGivenToGroups(string path) => IsForGroups(path) && !Excluding(path).Any() && Closest(path) is not null;

    /// <summary>The one group that gets all of a mod, or null.</summary>
    public string? GroupOf(SyncMod mod)
    {
        if (!mod.Paths.All(IsGivenToGroups)) return null;
        return mod.Paths.SelectMany(path => ForGroups(path).Select(only => only.Group).Distinct().Select(group => (path, group)))
            .GroupBy(entry => entry.group).ToList() is [var one] && one.Count() == mod.Paths.Count ? one.Key : null;
    }

    // ---- Changing groups ----

    public void AddGroup(string name, bool admins, IReadOnlyList<string> members)
    {
        name = name.Trim();
        if (name.Length is 0 or > LongestName || !name.All(c => char.IsLetterOrDigit(c) || c is '-' or '_'))
            throw new FileRefusedException($"Give the group a name of up to {LongestName} letters, digits, - and _.");
        if (Reserved.Contains(name, StringComparer.OrdinalIgnoreCase)) throw new FileRefusedException($"“{name}” has a meaning of its own. Choose another name.");
        if (ProfileNames().Contains(name, StringComparer.OrdinalIgnoreCase)) throw new FileRefusedException($"There is already a profile “{name}”. Choose another name.");
        WriteGroup(name, admins, Checked(admins, members), []);
    }

    public void ChangeGroup(string name, bool admins, IReadOnlyList<string> members)
    {
        var group = Group(name);
        if (!admins && members.Count == 0) RefuseIfOwning(group);
        WriteGroup(group.Name, admins, Checked(admins, members), group.Members);
    }

    public void RemoveGroup(string name)
    {
        var group = Group(name);
        RefuseIfOwning(group);
        _yaml.RemoveKey(Of(group.Name));
        if (_yaml.Names(Profiles).Count == 0) _yaml.RemoveKey([Profiles]);
    }

    // Without the group everyone would get them.
    private static void RefuseIfOwning(SyncGroup group)
    {
        if (group.Only.Count > 0) throw new FileRefusedException($"First choose who gets these: {string.Join(", ", group.Only)}");
    }

    private static List<string> Checked(bool admins, IReadOnlyList<string> members)
    {
        if (members.FirstOrDefault(member => !ProfileId().IsMatch(member)) is { } wrong)
            throw new FileRefusedException($"“{wrong}” is not the ID of an SPT profile, which has 24 digits and letters from a to f.");
        if (!admins && members.Count == 0) throw new FileRefusedException("Choose who is in the group.");
        return members.Select(member => member.ToLowerInvariant()).Distinct().ToList();
    }

    private void WriteGroup(string name, bool admins, List<string> members, IReadOnlyList<string> before)
    {
        if (admins && !(ProfileNames().Contains(name) && IsForAdmins(name))) _yaml.Set(Of(name, Admins), new YamlScalarNode("true"));
        foreach (var member in members.Except(before, StringComparer.OrdinalIgnoreCase)) _yaml.Add(Of(name, Members), YamlLists.Quoted(member));
        foreach (var member in before.Except(members, StringComparer.OrdinalIgnoreCase))
            TakeOut(Of(name, Members), node => node is YamlScalarNode { Value: { } id } && id.Trim().Equals(member, StringComparison.OrdinalIgnoreCase));
        if (!admins) _yaml.RemoveKey(Of(name, Admins));

        var now = Group(name);
        if (now.FikaAdmins != admins || !now.Members.ToHashSet(StringComparer.OrdinalIgnoreCase).SetEquals(members)) throw YamlLists.Unsafe();
    }

    /// <summary>Takes entries out of a list of a profile. NarcoNet does not start with some keys that have nothing in them, so those go too.</summary>
    private void TakeOut(string[] list, Func<YamlNode, bool> which)
    {
        var found = false;
        while (_yaml.Items(list).FirstOrDefault(which) is { } node)
        {
            _yaml.Remove(list, node);
            found = true;
        }
        if (!found || _yaml.Items(list).Count > 0) return;
        _yaml.RemoveKey(list);
        if (list.Length > 3 && _yaml.Names(list[..^1]).Count == 0) _yaml.RemoveKey(list[..^1]);
    }

    private void TakeOut(string[] list, string path) => TakeOut(list, node => PathOf(node) is { } named && SyncPattern.Trim(named)
        .Equals(path, StringComparison.OrdinalIgnoreCase));

    private static string? PathOf(YamlNode node) => node is YamlMappingNode map ? Value(map, "path") : (node as YamlScalarNode)?.Value;

    // ---- Changing who gets a mod ----

    public void SetSending(SyncMod mod, Sending sending, string? group)
    {
        if (group is null)
        {
            SetSending(mod, sending);
            return;
        }
        if (SendingLock(mod) is { } reason) throw new FileRefusedException($"{mod.Name}: {reason}");
        group = Group(group).Name;
        foreach (var path in mod.Paths)
        {
            var pattern = new SyncPattern(path);
            if (NeededByEveryone.Any(pattern.Covers)) throw new FileRefusedException($"{mod.Name}: Every player needs {path}.");
        }
        SetSending(mod, Sending.Everyone); // As it is for everyone in the group.
        foreach (var path in mod.Paths) _yaml.Add(Of(group, Only), YamlLists.Quoted(path));
        if (GroupOf(mod) != group) throw YamlLists.Unsafe();
    }

    private void TakeFromGroups(string path)
    {
        foreach (var group in ForGroups(path).Select(only => only.Group).Distinct()) TakeOut(Of(group, Only), path);
    }

    // ---- Whole files ----

    public FileRule FileRuleOf(string path, string? group = null) => FileSendingOf(path, group).Rule;

    /// <summary>What happens with a file, as NarcoNet works it out for a player of this group, or of none.</summary>
    public FileSending FileSendingOf(string path, string? group = null)
    {
        var own = new FileSending(FileRule.Own);
        if (group is not null) group = Group(group).Name;
        var only = ForGroups(path);
        if (Excluding(path).Any() || only.Count > 0 && !only.Any(o => o.Group == group)) return own;

        IEnumerable<Entry> entries = Entries();
        IEnumerable<FirstTimeEntry> once = FirstTimes(FirstTime);
        if (group is not null)
        {
            if (Covers(Of(group, "exclusions", "add"), path)) return own;
            var (without, not) = (Strings(Of(group, "syncPaths", "remove")), Strings(Of(group, "firstTime", "remove")));
            entries = entries.Where(entry => !without.Any(w => SyncPattern.Trim(w).Equals(entry.Path, StringComparison.OrdinalIgnoreCase)));
            var added = FirstTimes(Of(group, "firstTime", "add"));
            once = once.Where(rule => !not.Concat(added.Select(a => a.Pattern.Text)).Any(n => IsSameText(n, rule.Pattern.Text))).Concat(added);
        }
        if (entries.Where(entry => entry.Covers(path)).MaxBy(entry => entry.Path.Length) is not { Sending: Sending.Everyone }) return own;
        return once.Where(rule => rule.Pattern.Covers(path)).Select(rule => rule.Round).DefaultIfEmpty(0).Max() is > 0 and var round
            ? new FileSending(FileRule.Once, round) : new FileSending(FileRule.Always);
    }

    private static bool IsSameText(string one, string other) =>
        one.Trim().Replace('\\', '/').Equals(other.Trim().Replace('\\', '/'), StringComparison.OrdinalIgnoreCase);

    private List<FirstTimeEntry> FirstTimes(string[] list) => _yaml.Items(list).Select(node =>
    {
        if (PathOf(node) is not { } path) throw YamlLists.Unsafe();
        var round = node is YamlMappingNode map && map.Children.ContainsKey(new YamlScalarNode("round"))
            ? int.TryParse(Value(map, "round"), out var number) && number > 0 ? number : throw YamlLists.Unsafe() : 1;
        return new FirstTimeEntry(node, new SyncPattern(path), round);
    }).ToList();

    public void SetFileRules(string path, FileSending everyone, IReadOnlyDictionary<string, FileSending> others)
    {
        path = path.Trim().Replace('\\', '/');
        CheckFile(path);
        everyone = everyone.Clean;
        var wanted = Groups().ToDictionary(group => group.Name, _ => everyone);
        foreach (var (name, sending) in others) wanted[Group(name).Name] = sending.Clean;

        // A folder that is sent brings what is in it. In BepInEx/plugins that is right: the file is there with the mod or not at all.
        var nobody = everyone.Rule == FileRule.Own && wanted.Values.All(sending => sending.Rule == FileRule.Own);
        var mayStay = nobody && !IsIn(path, Config);
        if (!mayStay && IsAsWanted()) return;

        RefuseIfInTheWay(path, !nobody);
        ForgetFile(path);
        if (!nobody) WriteFile(path, everyone, wanted);
        if (!mayStay && !IsAsWanted()) throw InTheWay(path);

        bool IsAsWanted() => FileSendingOf(path) == everyone && wanted.All(group => FileSendingOf(path, group.Key) == group.Value);
    }

    private static void CheckFile(string path)
    {
        CheckForm(path);
        if (path.Contains('*') || path.Split('/').Length < 3 || !new[] { Config, Plugins, Patchers }.Any(folder => IsIn(path, folder)))
            throw new FileRefusedException("Choose a settings file inside BepInEx/config, plugins or patchers.");
        if (OwnFolders.Any(own => IsIn(path, own)) || NeededByEveryone.Any(new SyncPattern(path).Covers))
            throw new FileRefusedException($"{path} belongs to SPT, Fika or NarcoNet, so this cannot be set.");
    }

    private static string[][] FileLists(string group) =>
    [
        Of(group, Only), Of(group, "firstTime", "add"), Of(group, "firstTime", "remove"), Of(group, "syncPaths", "remove"),
        Of(group, "exclusions", "add"),
    ];

    private void RefuseIfInTheWay(string path, bool sent)
    {
        if (sent && Excluding(path).FirstOrDefault().Pattern is { } pattern)
            throw new FileRefusedException($"“{pattern.Text}” under Never send covers {path}. Remove that first.");
        if (Entries().Any(entry => entry.Path.Equals(path, StringComparison.OrdinalIgnoreCase) && !entry.IsSimple))
            throw new FileRefusedException($"{path} has more settings in config.yaml. Use Edit files for it.");
    }

    // Something wider than the file itself, that the owner wrote.
    private FileRefusedException InTheWay(string path)
    {
        var wide = FirstTimes(FirstTime).Select(rule => rule.Pattern.Text).Concat(Entries().Select(entry => entry.Path))
            .FirstOrDefault(text => new SyncPattern(text) is var pattern && pattern.Covers(path) && !pattern.Names(path));
        return wide is null ? YamlLists.Unsafe()
            : new FileRefusedException($"“{wide}” in config.yaml covers {path}, so this cannot be set here. Use Edit files for it.");
    }

    private void ForgetFile(string path)
    {
        RemoveEntry(path);
        while (FirstTimes(FirstTime).FirstOrDefault(rule => rule.Pattern.Names(path)) is { } rule) _yaml.Remove(FirstTime, rule.Node);
        foreach (var name in Groups().Select(group => group.Name))
        foreach (var list in FileLists(name)) TakeOut(list, path);
    }

    private void WriteFile(string path, FileSending everyone, Dictionary<string, FileSending> groups)
    {
        var forGroupsAlone = everyone.Rule == FileRule.Own;
        if (SendingOf(path) != Sending.Everyone) _yaml.Add(SyncPaths, YamlLists.Quoted(path));
        if (everyone.Rule == FileRule.Once) _yaml.Add(FirstTime, OnceEntry(path, everyone.Round));
        foreach (var (name, sending) in groups.Where(group => group.Value != everyone))
        {
            if (sending.Rule == FileRule.Own) LeaveOut(path, name);
            else if (forGroupsAlone) _yaml.Add(Of(name, Only), YamlLists.Quoted(path));
            if (sending.Rule == FileRule.Once) _yaml.Add(Of(name, "firstTime", "add"), OnceEntry(path, sending.Round));
            else if (sending.Rule == FileRule.Always && everyone.Rule == FileRule.Once)
                _yaml.Add(Of(name, "firstTime", "remove"), YamlLists.Quoted(path));
        }
    }

    // A path that is named under syncPaths is sent whatever the exclusions say. What a folder brings has to be excluded.
    private void LeaveOut(string path, string group)
    {
        if (Entries().Any(entry => entry.Path.Equals(path, StringComparison.OrdinalIgnoreCase)))
            _yaml.Add(Of(group, "syncPaths", "remove"), YamlLists.Quoted(path));
        if (FileRuleOf(path, group) != FileRule.Own) _yaml.Add(Of(group, "exclusions", "add"), YamlLists.Quoted(path));
    }

    private static YamlNode OnceEntry(string path, int round) => round <= 1 ? YamlLists.Quoted(path)
        : new YamlMappingNode("path", YamlLists.Quoted(path), "round", round.ToString());
}
