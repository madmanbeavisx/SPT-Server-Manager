using System.Text;

namespace Manager.Core.Files;

/// <summary>Which files are settings that people can edit, and how their text is read and written.</summary>
internal static class EditableText
{
    public const int MaxBytes = 1024 * 1024;

    private static readonly HashSet<string> Types = new(StringComparer.OrdinalIgnoreCase)
    {
        ".json", ".jsonc", ".json5", ".yaml", ".yml", ".ini", ".cfg", ".conf", ".toml", ".txt", ".xml",
    };

    private static readonly UTF8Encoding Utf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

    /// <summary>What some programs put at the start of a text file.</summary>
    public static readonly byte[] Mark = [0xEF, 0xBB, 0xBF];

    // The ".deps.json" next to a DLL is made with it and is no setting.
    public static bool HasRightType(string name) =>
        Types.Contains(Path.GetExtension(name))
        && !name.EndsWith(".deps.json", StringComparison.OrdinalIgnoreCase)
        && !name.EndsWith(".runtimeconfig.json", StringComparison.OrdinalIgnoreCase);

    public static string Decode(ReadOnlySpan<byte> content)
    {
        try
        {
            var text = Utf8.GetString(content.StartsWith(Mark) ? content[Mark.Length..] : content);
            if (!text.Contains('\0')) return text;
        }
        catch (DecoderFallbackException)
        {
        }
        throw new FileRefusedException("This is not a normal text file, so it cannot be edited here.");
    }

    public static byte[] Encode(string text)
    {
        try
        {
            return Utf8.GetBytes(text);
        }
        catch (EncoderFallbackException)
        {
            throw new FileRefusedException("The text has a character that cannot be saved.");
        }
    }

    public static FileRefusedException TooLarge() => new("Files over 1 MB cannot be edited here.");
}
