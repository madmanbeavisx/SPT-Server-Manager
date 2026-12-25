using System.Text;
using System.Text.RegularExpressions;

namespace Manager.Core.NarcoNet;

/// <summary>
/// NarcoNet's patterns for files that are not sent, read the way NarcoNet reads them: "*" stays in one folder, "**"
/// does not, everything else is taken literally, and letter case does not matter. A pattern also covers what is in it.
/// </summary>
internal sealed class SyncPattern
{
    private const string OneName = "[^/]+";
    private const string AnyFolders = "(.+/)?";

    // Stands for whatever is in a folder. No real file has this name.
    private const string Anything = "\u0001";

    private readonly Lazy<Regex> _regex; // Making one takes long, and many are only asked for their name.

    public SyncPattern(string text)
    {
        Text = text;
        Path = Trim(text);
        _regex = new Lazy<Regex>(() => new Regex($"^{Translate(text.Trim())}($|/)",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.NonBacktracking));
    }

    /// <summary>As it is written in the file.</summary>
    public string Text { get; }

    /// <summary>The file or folder it names, if it has no wildcards.</summary>
    public string Path { get; }

    /// <summary>Whether it is about this one file or folder and nothing else.</summary>
    public bool Names(string path) => Path.Equals(path, StringComparison.OrdinalIgnoreCase);

    /// <summary>Whether nothing of this file or folder is sent.</summary>
    public bool Covers(string path) => _regex.Value.IsMatch(path) || _regex.Value.IsMatch($"{path}/{Anything}");

    /// <summary>"BepInEx\plugins\x/" and "BepInEx/plugins/x/**" are both the folder "BepInEx/plugins/x".</summary>
    public static string Trim(string path)
    {
        path = path.Trim().Replace('\\', '/');
        if (path.EndsWith("/**", StringComparison.Ordinal)) path = path[..^3];
        return path.TrimEnd('/');
    }

    private static string Translate(string text)
    {
        if (text.EndsWith('/')) text += "**";
        var rest = text.EndsWith("**", StringComparison.Ordinal); // At the end, "**" is everything below.
        if (rest) text = text[..^2];

        var regex = new StringBuilder();
        for (var i = 0; i < text.Length; i++)
        {
            if (text[i] != '*') regex.Append(Regex.Escape(text[i].ToString()));
            else if (string.CompareOrdinal(text, i, "**/", 0, 3) == 0) (_, i) = (regex.Append(AnyFolders), i + 2);
            else if (string.CompareOrdinal(text, i, "**", 0, 2) == 0) (_, i) = (regex.Append(AnyFolders + OneName), i + 1);
            else regex.Append(OneName);
        }
        return rest ? regex.Append(".+").ToString() : regex.ToString();
    }
}
