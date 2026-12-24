namespace Manager.Core.Mods;

/// <summary>Files that are only there for people to read, such as LICENSE and README.md. No mod loads them.</summary>
internal static class DocumentFile
{
    private static readonly HashSet<string> Names = new(StringComparer.OrdinalIgnoreCase)
    {
        "LICENSE", "LICENCE", "COPYING", "NOTICE", "README", "CHANGELOG", "CREDITS",
    };

    private static readonly HashSet<string> Extensions = new(StringComparer.OrdinalIgnoreCase) { "", ".txt", ".md" };

    public static bool Is(string path)
    {
        var name = path[(path.LastIndexOf('/') + 1)..];
        return Names.Contains(Path.GetFileNameWithoutExtension(name)) && Extensions.Contains(Path.GetExtension(name));
    }
}
