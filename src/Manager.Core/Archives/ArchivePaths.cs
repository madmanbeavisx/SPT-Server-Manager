namespace Manager.Core.Archives;

/// <summary>Path rules for untrusted archive entries.</summary>
internal static class ArchivePaths
{
    internal const string Unsafe = "This archive has an unsafe file path.";

    /// <summary>Splits on either separator, and refuses paths that could leave their folder.</summary>
    public static string[] Split(string path)
    {
        var normal = path.Replace('\\', '/');
        var parts = normal.Split('/').Where(p => p is not ("" or ".")).ToArray();
        if (normal.StartsWith('/') || parts.Length == 0 || parts.Any(IsUnsafe))
            throw new ModRefusedException(Unsafe);
        return parts;
    }

    /// <summary>The full path of a file that must end up inside <paramref name="root"/>.</summary>
    public static string Resolve(string root, string relative)
    {
        var fullRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));
        var full = Path.GetFullPath(Path.Combine(fullRoot, relative));
        if (!full.StartsWith(fullRoot + Path.DirectorySeparatorChar, StringComparison.Ordinal))
            throw new ModRefusedException(Unsafe);
        return full;
    }

    // ':' covers drive letters. Only dots and spaces covers "..", which Windows also reads from ".. ".
    private static bool IsUnsafe(string part) =>
        part.Contains(':') || part.Any(char.IsControl) || part.TrimEnd('.', ' ').Length == 0;
}
