using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Manager.Core.Files;
using YamlDotNet.Core;
using YamlDotNet.Core.Events;
using YamlDotNet.RepresentationModel;

namespace Manager.Core.NarcoNet;

/// <summary>
/// Adds and removes entries of lists and keys in a YAML text. Only the lines of those change, so that comments and
/// everything else stay as they are. After each change the text is read again, and it must say exactly what it said
/// before plus the change. If not, or if the text is laid out in an unusual way, the change is refused.
/// </summary>
internal sealed partial class YamlLists
{
    private const string Profiles = "profiles";

    private YamlMappingNode _root;

    public YamlLists(string text)
    {
        Text = text.ReplaceLineEndings("\n");
        _root = Load(Text);
    }

    public string Text { get; private set; }

    public static FileRefusedException Unsafe() => new(
        "NarcoNet's config.yaml is laid out in a way that this page cannot change safely. Use Edit files for it. Nothing was changed.");

    /// <summary>The entries of the list with these keys, or none if there is no such list.</summary>
    public IReadOnlyList<YamlNode> Items(params string[] keys)
    {
        YamlNode node = _root;
        foreach (var (key, depth) in keys.Select((key, depth) => (key, depth)))
        {
            if (IsEmpty(node)) return [];
            if (node is not YamlMappingNode map) throw Unsafe();
            if (Entry(map, keys, depth) is not { } entry) return [];
            node = entry.Value;
        }
        if (IsEmpty(node)) return [];
        return node is YamlSequenceNode list ? [.. list.Children] : throw Unsafe();
    }

    public void Remove(string[] keys, YamlNode item)
    {
        var list = (YamlSequenceNode)Find(keys)!;
        var lines = Lines();
        var first = DashLine(list, item, lines);
        lines.RemoveRange(first, LastLine(item) - first + 1);
        list.Children.Remove(item);
        Accept(lines);
    }

    public void Add(string[] keys, YamlNode item) => Put(keys, new YamlSequenceNode(item));

    /// <summary>Gives a key this value, in place of the single value it may have.</summary>
    public void Set(string[] keys, YamlScalarNode value) => Put(keys, value);

    /// <summary>Takes a key away with everything in it. Does nothing if it is not there.</summary>
    public void RemoveKey(string[] keys)
    {
        if (Find(keys[..^1]) is not YamlMappingNode map || Entry(map, keys, keys.Length - 1) is not { } entry) return;
        var lines = Lines();
        var first = (int)entry.Key.Start.Line - 1;
        if (map.Style == MappingStyle.Flow || !string.IsNullOrWhiteSpace(lines[first][..((int)entry.Key.Start.Column - 1)])) throw Unsafe();
        var last = IsEmpty(entry.Value) && entry.Value is YamlScalarNode ? first : LastLine(entry.Value);
        lines.RemoveRange(first, last - first + 1);
        map.Children.Remove(entry.Key);
        Accept(lines);
    }

    /// <summary>The keys in the mapping with these keys, or none if there is no such mapping.</summary>
    public IReadOnlyList<string> Names(params string[] keys) => Find(keys) switch
    {
        null => [],
        { } node when IsEmpty(node) => [],
        YamlMappingNode map => map.Children.Keys.Select(key => (key as YamlScalarNode)?.Value?.Trim() ?? throw Unsafe()).ToList(),
        _ => throw Unsafe(),
    };

    /// <summary>The single value of a key, or null.</summary>
    public string? Value(params string[] keys) => (Find(keys) as YamlScalarNode)?.Value;

    // A list with one entry is added to the list that is there. A single value takes the place of the one before.
    private void Put(string[] keys, YamlNode value)
    {
        var lines = Lines();
        YamlMappingNode map = _root;
        for (var depth = 0; ; depth++)
        {
            if (map.Style == MappingStyle.Flow) throw Unsafe();
            if (Entry(map, keys, depth) is not { } entry)
            {
                // The rest of the keys go to the end of what is there.
                var first = map.Children.Keys.First();
                lines.InsertRange(LastLine(map) + 1, Write(keys[depth..], value, (int)first.Start.Column - 1));
                map.Children.Add(new YamlScalarNode(keys[depth]), Nest(keys[(depth + 1)..], value));
                break;
            }
            if (IsEmpty(entry.Value))
            {
                var line = (int)entry.Key.Start.Line - 1;
                ClearValue(lines, line, entry);
                var indent = (int)entry.Key.Start.Column - 1 + 2;
                if (depth == keys.Length - 1 && value is YamlScalarNode)
                    lines[line] = lines[line].Insert((int)entry.Key.End.Column, " " + Write(value));
                else lines.InsertRange(line + 1, Write(keys[(depth + 1)..], value, indent));
                map.Children[entry.Key] = Nest(keys[(depth + 1)..], value);
                break;
            }
            if (depth == keys.Length - 1)
            {
                if (value is YamlScalarNode)
                {
                    var (start, end) = (entry.Value.Start, entry.Value.End);
                    if (entry.Value is not YamlScalarNode { Style: not (ScalarStyle.Literal or ScalarStyle.Folded) } || start.Line != end.Line) throw Unsafe();
                    var at = (int)start.Line - 1;
                    lines[at] = lines[at][..((int)start.Column - 1)] + Write(value) + lines[at][((int)end.Column - 1)..];
                    map.Children[entry.Key] = value;
                    break;
                }
                if (entry.Value is not YamlSequenceNode list) throw Unsafe();
                var item = ((YamlSequenceNode)value).Children[0];
                var last = list.Children[^1];
                var line = lines[DashLine(list, last, lines)];
                lines.InsertRange(LastLine(last) + 1, Write([], value, line.Length - line.TrimStart(' ').Length));
                list.Children.Add(item);
                break;
            }
            map = entry.Value as YamlMappingNode ?? throw Unsafe();
        }
        Accept(lines);
    }

    public static YamlScalarNode Quoted(string value) => new(value) { Style = ScalarStyle.DoubleQuoted };

    private List<string> Lines() => [.. Text.Split('\n')];

    private void Accept(List<string> lines)
    {
        var text = string.Join('\n', lines);
        YamlMappingNode root;
        try
        {
            root = Load(text);
        }
        catch (FileRefusedException)
        {
            throw Unsafe();
        }
        if (Describe(root) != Describe(_root)) throw Unsafe();
        (Text, _root) = (text, root);
    }

    private YamlNode? Find(string[] keys)
    {
        YamlNode node = _root;
        for (var depth = 0; depth < keys.Length; depth++)
        {
            if (node is not YamlMappingNode map || Entry(map, keys, depth) is not { } entry) return null;
            node = entry.Value;
        }
        return node;
    }

    // NarcoNet ignores letter case in the names of profiles, and only there.
    private static KeyValuePair<YamlNode, YamlNode>? Entry(YamlMappingNode map, string[] keys, int depth)
    {
        var comparison = depth == 1 && keys[0] == Profiles ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        foreach (var entry in map.Children)
            if (entry.Key is YamlScalarNode { Value: { } name } && name.Trim().Equals(keys[depth], comparison)) return entry;
        return null;
    }

    private static bool IsEmpty(YamlNode node) => node switch
    {
        YamlScalarNode { Style: ScalarStyle.Plain, Value: null or "" or "~" or "null" } => true,
        YamlSequenceNode list => list.Children.Count == 0,
        YamlMappingNode map => map.Children.Count == 0,
        _ => false,
    };

    /// <summary>Takes away a written-out empty value, such as [].</summary>
    private static void ClearValue(List<string> lines, int line, KeyValuePair<YamlNode, YamlNode> entry)
    {
        var after = (int)entry.Key.End.Column - 1;
        var match = EmptyValue().Match(lines[line][after..]);
        if (!match.Success) throw Unsafe();
        lines[line] = lines[line][..after] + ":" + match.Groups[1].Value;
    }

    [GeneratedRegex(@"^\s*:\s*(?:\[\s*\]|\{\s*\}|~|null)?(\s*|\s+#.*)$")]
    private static partial Regex EmptyValue();

    /// <summary>The line that an entry starts on, if it looks like "  - entry".</summary>
    private static int DashLine(YamlSequenceNode list, YamlNode item, List<string> lines)
    {
        var line = (int)item.Start.Line - 1;
        var before = lines[line][..((int)item.Start.Column - 1)];
        return list.Style != SequenceStyle.Flow && Dash().IsMatch(before) ? line : throw Unsafe();
    }

    [GeneratedRegex("^ *- +$")]
    private static partial Regex Dash();

    // A block's own end is only found at the next entry, after comments and empty lines. So this looks at what is in it.
    private static int LastLine(YamlNode node) => node switch
    {
        YamlScalarNode { Style: ScalarStyle.Literal or ScalarStyle.Folded } => throw Unsafe(),
        YamlScalarNode { Value: null or "" } => (int)node.Start.Line - 1,
        YamlSequenceNode { Style: not SequenceStyle.Flow } list when list.Children.Count > 0 => list.Children.Max(LastLine),
        YamlMappingNode { Style: not MappingStyle.Flow } map when map.Children.Count > 0 =>
            map.Children.Max(entry => Math.Max(LastLine(entry.Key), IsEmpty(entry.Value) && entry.Value is YamlScalarNode ? 0 : LastLine(entry.Value))),
        _ => (int)node.End.Line - 1,
    };

    private static List<string> Write(string[] keys, YamlNode value, int indent)
    {
        var lines = new List<string>();
        foreach (var key in keys)
        {
            lines.Add(new string(' ', indent) + key + ":");
            indent += 2;
        }
        if (value is not YamlSequenceNode { Children: [var item] })
        {
            lines[^1] += " " + Write(value);
            return lines;
        }
        var space = new string(' ', indent);
        if (item is YamlMappingNode map)
            lines.AddRange(map.Children.Select((entry, i) => $"{space}{(i == 0 ? "- " : "  ")}{entry.Key}: {Write(entry.Value)}"));
        else
            lines.Add($"{space}- {Write(item)}");
        return lines;
    }

    private static string Write(YamlNode node)
    {
        var scalar = (YamlScalarNode)node;
        return scalar.Style == ScalarStyle.DoubleQuoted
            ? $"\"{scalar.Value!.Replace("\\", "\\\\").Replace("\"", "\\\"")}\""
            : scalar.Value!;
    }

    private static YamlNode Nest(string[] keys, YamlNode value) => keys.Length == 0
        ? value
        : new YamlMappingNode(new YamlScalarNode(keys[0]), Nest(keys[1..], value));

    private static YamlMappingNode Load(string text)
    {
        if (FileSyntax.Mistake("config.yaml", text) is { } mistake) throw new FileRefusedException("NarcoNet's config.yaml: " + mistake);

        // An anchor makes one part of the text stand in several places.
        var parser = new Parser(new StringReader(text));
        while (parser.MoveNext())
            if (parser.Current is AnchorAlias or NodeEvent { Anchor.IsEmpty: false } or NodeEvent { Tag.IsEmpty: false }) throw Unsafe();

        var stream = new YamlStream();
        stream.Load(new StringReader(text));
        return stream.Documents is [{ RootNode: YamlMappingNode { Children.Count: > 0 } root }] ? root : throw Unsafe();
    }

    /// <summary>Everything the text says, without how it is laid out.</summary>
    private static string Describe(YamlNode node)
    {
        if (IsEmpty(node)) return "~";
        var text = new StringBuilder();
        switch (node)
        {
            case YamlScalarNode scalar:
                return (scalar.Style == ScalarStyle.Plain || scalar.Style == ScalarStyle.Any ? "" : "=") + JsonSerializer.Serialize(scalar.Value);
            case YamlSequenceNode list:
                foreach (var child in list.Children) text.Append(Describe(child)).Append(',');
                return $"[{text}]";
            default:
                foreach (var (key, value) in ((YamlMappingNode)node).Children) text.Append(Describe(key)).Append(':').Append(Describe(value)).Append(',');
                return $"{{{text}}}";
        }
    }
}
