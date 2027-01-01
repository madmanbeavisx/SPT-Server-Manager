using System.Text;

namespace Manager.Core.Chat;

/// <summary>Makes texts of others safe to show in Discord.</summary>
public static class ChatText
{
    private const string Special = @"\*_~`|>#[]<@:";
    public const int LongestName = 80;

    /// <summary>On one line and without any formatting, mention or link text.</summary>
    public static string Plain(string text, int longest = LongestName)
    {
        text = string.Join(' ', text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        return Escape(Cut(new string(text.Where(c => !char.IsControl(c)).ToArray()), longest));
    }

    public static string Escape(string text)
    {
        var safe = new StringBuilder(text.Length + 16);
        foreach (var c in text)
        {
            if (Special.Contains(c)) safe.Append('\\');
            safe.Append(c);
        }
        return safe.ToString();
    }

    public static string Cut(string text, int longest)
    {
        if (text.Length <= longest) return text;
        var end = longest - 1;
        if (char.IsHighSurrogate(text[end - 1])) end--; // Not through the middle of an emoji.
        return text[..end].TrimEnd() + "…";
    }

    public static string Count(int number, string one, string many) => number == 1 ? $"1 {one}" : $"{number} {many}";

    /// <summary>A time that Discord shows in each reader's own zone.</summary>
    public static string Time(DateTimeOffset at) => $"<t:{at.ToUnixTimeSeconds()}:f>";

    /// <summary>Such as "5 minutes ago". Discord counts it up by itself.</summary>
    public static string Ago(DateTimeOffset at) => $"<t:{at.ToUnixTimeSeconds()}:R>";
}
