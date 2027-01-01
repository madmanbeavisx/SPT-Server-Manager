using System.Net;
using System.Text.RegularExpressions;

namespace Manager.Core.Chat;

/// <summary>Turns release notes of mods into short plain lines for Discord. The result is safe to show.</summary>
public static partial class NotesText
{
    /// <summary>More than this is not looked at, as it would be cut off anyway.</summary>
    private const int LongestInput = 20_000;

    /// <summary>From the Forge, which has HTML.</summary>
    public static string FromHtml(string html)
    {
        html = Hidden().Replace(Start(html), "");
        html = Item().Replace(html.Replace('\n', ' '), "\n• ");
        return Lines(WebUtility.HtmlDecode(Tag().Replace(Break().Replace(html, "\n"), "")));
    }

    /// <summary>From GitHub, which has Markdown.</summary>
    public static string FromMarkdown(string text)
    {
        text = Hidden().Replace(Start(text).Replace("\r", ""), "");
        text = Link().Replace(text, "$1");
        text = Bullet().Replace(Heading().Replace(text, ""), "• ");
        return Lines(WebUtility.HtmlDecode(Tag().Replace(text, "")).Replace("**", "").Replace("__", "").Replace("`", ""));
    }

    private static string Start(string text) => text.Length > LongestInput ? text[..LongestInput] : text;

    private static string Lines(string text) => string.Join('\n', text.Split('\n')
        .Select(line => string.Join(' ', line.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)))
        .Where(line => line.Length > 0 && line != "•").Select(ChatText.Escape));

    [GeneratedRegex(@"<!--.*?(-->|$)|<(script|style)\b.*?(</\2\s*>|$)", RegexOptions.IgnoreCase | RegexOptions.Singleline)]
    private static partial Regex Hidden();

    [GeneratedRegex(@"<li\b[^>]*>(\s*<p\b[^>]*>)?", RegexOptions.IgnoreCase)]
    private static partial Regex Item();

    [GeneratedRegex(@"<(br|hr)\b[^>]*>|</?(p|div|h[1-6]|ul|ol|li|tr|table|pre|blockquote|details|summary)\b[^>]*>", RegexOptions.IgnoreCase)]
    private static partial Regex Break();

    [GeneratedRegex(@"</?[a-zA-Z][^<>]*>")]
    private static partial Regex Tag();

    [GeneratedRegex(@"!?\[([^\[\]\n]*)\]\([^()\n]*\)")]
    private static partial Regex Link();

    [GeneratedRegex(@"^[ \t]*#{1,6}[ \t]+", RegexOptions.Multiline)]
    private static partial Regex Heading();

    [GeneratedRegex(@"^[ \t]*[-*+][ \t]+", RegexOptions.Multiline)]
    private static partial Regex Bullet();
}
