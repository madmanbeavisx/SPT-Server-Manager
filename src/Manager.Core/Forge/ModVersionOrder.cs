namespace Manager.Core.Forge;

/// <summary>Strategy: orders mod version numbers, oldest first. A pre-release comes before its release.</summary>
public sealed class ModVersionOrder : IComparer<string>
{
    public static readonly ModVersionOrder Instance = new();

    /// <summary>Whether two texts mean one version, such as "3.0.0" and "v3.0".</summary>
    public static bool Same(string x, string y) => Instance.Compare(x, y) == 0;

    public int Compare(string? x, string? y)
    {
        var (a, b) = (Split(x), Split(y));
        var order = CompareParts(a.Numbers, b.Numbers, "0");
        if (order != 0) return order;
        if (a.Label.Length == 0 || b.Label.Length == 0) return b.Label.Length.CompareTo(a.Label.Length);
        return CompareParts(a.Label, b.Label, "");
    }

    private static (string[] Numbers, string[] Label) Split(string? version)
    {
        var parts = (version ?? "").Trim().TrimStart('v').Split('+')[0].Split('-', 2);
        return (parts[0].Split('.'), parts.Length > 1 ? parts[1].Split('.') : []);
    }

    private static int CompareParts(string[] a, string[] b, string missing)
    {
        for (var i = 0; i < Math.Max(a.Length, b.Length); i++)
        {
            var x = i < a.Length ? a[i] : missing;
            var y = i < b.Length ? b[i] : missing;
            var order = long.TryParse(x, out var n) && long.TryParse(y, out var m)
                ? n.CompareTo(m)
                : string.CompareOrdinal(x, y);
            if (order != 0) return order;
        }
        return 0;
    }
}
