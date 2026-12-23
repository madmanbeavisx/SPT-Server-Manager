using static Manager.Core.Mods.LinkSafeFiles;

namespace Manager.Core.Mods;

/// <summary>A path below user/mods: as it is on disk now, and as it will be spelled after the renames.</summary>
internal sealed record PlannedPath(string[] Current, string[] Final)
{
    public override string ToString() => string.Join('/', Final);
}

/// <summary>
/// Works out how an update spells its paths. The new archive's spelling wins, and what this mod has on disk
/// under another letter case is renamed to it. A folder another mod has files in keeps its spelling.
/// Planning changes nothing on disk, so it can all be checked before <see cref="Rename"/>.
/// </summary>
internal sealed class SpellingPlan(string root, IReadOnlyList<string[]> mine, IReadOnlyList<string[]> theirs)
{
    private readonly Dictionary<string, (string Current, string Final)> _seen = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, string> _renames = new(StringComparer.Ordinal);
    private readonly List<(string[] Parents, string From, string To)> _ordered = [];

    /// <summary>A path from the new archive.</summary>
    public PlannedPath Incoming(string[] parts)
    {
        var current = new string[parts.Length];
        var final = new string[parts.Length];
        for (var i = 0; i < parts.Length; i++)
        {
            var key = string.Join('/', parts.Take(i + 1));
            if (!_seen.TryGetValue(key, out var names))
                _seen[key] = names = Decide(current[..i], final[..i], parts, i);
            (current[i], final[i]) = names;
        }
        return new PlannedPath(current, final);
    }

    /// <summary>A recorded path of the installed version. Call after every <see cref="Incoming"/>.</summary>
    public PlannedPath Recorded(string[] parts)
    {
        var current = new string[parts.Length];
        var final = new string[parts.Length];
        for (var i = 0; i < parts.Length; i++)
        {
            current[i] = OnDisk(current[..i], parts[i]) ?? parts[i];
            final[i] = _renames.GetValueOrDefault(string.Join('/', current.Take(i + 1)), current[i]);
        }
        return new PlannedPath(current, final);
    }

    public void Rename()
    {
        // Folders are planned before what is inside them.
        foreach (var (parents, from, to) in _ordered)
        {
            var folder = Join(root, parents);
            // In two steps, because Windows sees both spellings as one name.
            var temp = Path.Combine(folder, "rename-" + Guid.NewGuid().ToString("N"));
            Move(Path.Combine(folder, from), temp);
            Move(temp, Path.Combine(folder, to));
        }

        static void Move(string from, string to)
        {
            if (Directory.Exists(from)) Directory.Move(from, to);
            else File.Move(from, to);
        }
    }

    private (string Current, string Final) Decide(string[] current, string[] final, string[] parts, int i)
    {
        var name = parts[i];
        var match = OnDisk(current, name);
        // Nothing there yet, or exactly the new spelling, which wins over any other next to it.
        if (match is null || match == name) return (name, name);

        var path = parts[..(i + 1)];
        var recorded = mine.FirstOrDefault(p => StartsWith(p, path))?[i];
        match = OnDisk(current, recorded ?? name)!;

        var isFile = i == parts.Length - 1;
        // A folder where a file goes, or the other way round: nothing to rename.
        if (Directory.Exists(Join(root, [.. current, match])) == isFile) return (match, name);

        var shared = !isFile && theirs.Any(p => p.Length > i + 1 && StartsWith(p, path));
        var ours = recorded is not null
            || (mine.Any(p => Same(p[0], parts[0])) && !theirs.Any(p => Same(p[0], parts[0])));
        if (ours && !shared)
        {
            _renames[string.Join('/', current.Append(match))] = name;
            _ordered.Add((final, match, name));
            return (match, name);
        }

        // Not ours to rename. A folder is used as it is; a file is left alone and the new one goes next to it.
        return isFile ? (name, name) : (match, match);
    }

    // Never looks inside a link.
    private string? OnDisk(string[] folders, string name) =>
        FirstLink(root, folders) >= 0 ? null : Find(Join(root, folders), name);

    private static bool StartsWith(string[] parts, string[] start) =>
        parts.Length >= start.Length && start.Select((name, i) => Same(name, parts[i])).All(same => same);

    private static bool Same(string a, string b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);
}
