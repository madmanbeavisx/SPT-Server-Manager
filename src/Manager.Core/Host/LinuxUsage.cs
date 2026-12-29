using System.Globalization;

namespace Manager.Core.Host;

public sealed class LinuxUsage(Func<long?> own, string proc = "/proc") : IUsageSource
{
    public (long Busy, long All, int Cores)? Cpu()
    {
        var lines = LinuxFiles.Lines(Path.Combine(proc, "stat"));
        var counts = lines.FirstOrDefault(line => line.StartsWith("cpu ", StringComparison.Ordinal))?
            .Split(' ', StringSplitOptions.RemoveEmptyEntries).Skip(1).Take(8).Select(LinuxFiles.Number).ToArray();
        if (counts is not { Length: 8 }) return null;
        var cores = lines.Count(line => line.StartsWith("cpu", StringComparison.Ordinal) && char.IsAsciiDigit(line.ElementAtOrDefault(3)));
        var all = counts.Sum();
        return (all - counts[3] - counts[4], all, cores); // Without idle, and waiting for the disk.
    }

    public (long Used, long Total)? Memory()
    {
        var values = LinuxFiles.Values(Path.Combine(proc, "meminfo"));
        return values.TryGetValue("MemTotal:", out var total) && values.TryGetValue("MemAvailable:", out var free)
            ? ((total - free) * 1024, total * 1024) : null;
    }

    public long? Own() => own();
}

/// <summary>Reads the small text files in which Linux tells about itself.</summary>
internal static class LinuxFiles
{
    public static string[] Lines(string file)
    {
        try
        {
            return File.ReadAllLines(file);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return [];
        }
    }

    public static Dictionary<string, long> Values(string file) => Lines(file)
        .Select(line => line.Split(' ', StringSplitOptions.RemoveEmptyEntries))
        .Where(parts => parts.Length > 1)
        .DistinctBy(parts => parts[0])
        .ToDictionary(parts => parts[0], parts => Number(parts[1]));

    public static long Number(string text) => long.TryParse(text, CultureInfo.InvariantCulture, out var number) ? number : 0;
}
