using System.Globalization;

namespace Manager.Core.Host;

/// <summary>What this server uses. Null for what cannot be read here, or is not known yet. Sizes are in bytes.</summary>
/// <param name="Cpu">How busy the whole computer is, from 0 to 1.</param>
/// <param name="OwnMemory">Used by SPT and the manager together.</param>
/// <param name="SptSize">Profiles, server mods and SPT's logs.</param>
public sealed record Usage(
    double? Cpu, int Cores, long? OwnMemory, long? Memory, long? MemoryTotal,
    long? Disk, long? DiskTotal, long? SptSize, long? BackupsSize);

/// <summary>Reads what Linux says about the computer and the container. Asking often costs little.</summary>
public sealed class UsageReader(ManagerPaths paths, TimeProvider time, string proc = "/proc", string cgroup = "/sys/fs/cgroup")
{
    private static readonly TimeSpan ShortestSample = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan SizesStayGood = TimeSpan.FromMinutes(5); // Adding up many files takes a while.

    private readonly Lock _lock = new();
    private (long Busy, long All, DateTimeOffset At)? _sample;
    private double? _cpu;
    private int _cores;
    private (long Spt, long Backups)? _sizes;
    private DateTimeOffset _sizesFrom;
    private Task _measuring = Task.CompletedTask;

    public Usage Read()
    {
        lock (_lock)
        {
            MeasureCpu();
            MeasureSizes();
            var (memory, total) = Memory();
            var (disk, diskTotal) = Disk();
            return new Usage(_cpu, _cores, OwnMemory(), memory, total, disk, diskTotal, _sizes?.Spt, _sizes?.Backups);
        }
    }

    /// <summary>Done when the sizes that the last <see cref="Read"/> asked for are known.</summary>
    internal Task Measuring => _measuring;

    // Linux counts since it started, so how busy it is comes from two looks.
    private void MeasureCpu()
    {
        var now = time.GetUtcNow();
        if (_sample is { } recent && now - recent.At < ShortestSample) return;
        var lines = Lines(Path.Combine(proc, "stat"));
        var counts = lines.FirstOrDefault(line => line.StartsWith("cpu ", StringComparison.Ordinal))?
            .Split(' ', StringSplitOptions.RemoveEmptyEntries).Skip(1).Take(8).Select(Number).ToArray();
        if (counts is not { Length: 8 }) return;

        _cores = lines.Count(line => line.StartsWith("cpu", StringComparison.Ordinal) && char.IsAsciiDigit(line.ElementAtOrDefault(3)));
        var all = counts.Sum();
        var busy = all - counts[3] - counts[4]; // Without idle, and waiting for the disk.
        if (_sample is { } last && all > last.All) _cpu = Math.Clamp((double)(busy - last.Busy) / (all - last.All), 0, 1);
        _sample = (busy, all, now);
    }

    private (long?, long?) Memory()
    {
        var values = Values(Path.Combine(proc, "meminfo"));
        return values.TryGetValue("MemTotal:", out var total) && values.TryGetValue("MemAvailable:", out var free)
            ? ((total - free) * 1024, total * 1024) : (null, null);
    }

    private long? OwnMemory()
    {
        if (Lines(Path.Combine(cgroup, "memory.current")) is not [var text, ..]) return null;
        // Files that Linux only keeps in memory while there is room do not count.
        return Math.Max(0, Number(text) - Values(Path.Combine(cgroup, "memory.stat")).GetValueOrDefault("inactive_file"));
    }

    private (long?, long?) Disk()
    {
        try
        {
            var drive = new DriveInfo(paths.DataDir);
            return (drive.TotalSize - drive.TotalFreeSpace, drive.TotalSize);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return (null, null);
        }
    }

    private void MeasureSizes()
    {
        var now = time.GetUtcNow();
        if (!_measuring.IsCompleted || _sizes is not null && now - _sizesFrom < SizesStayGood) return;
        _sizesFrom = now;
        _measuring = Task.Run(() =>
        {
            var sizes = (Size(Path.Combine(paths.SptDir, "user")), Size(paths.Backups));
            lock (_lock) _sizes = sizes;
        });
    }

    private static long Size(string folder)
    {
        try
        {
            return new DirectoryInfo(folder).EnumerateFiles("*", new EnumerationOptions
            {
                RecurseSubdirectories = true, IgnoreInaccessible = true, AttributesToSkip = FileAttributes.ReparsePoint, // Links.
            }).Sum(Length);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return 0;
        }
    }

    private static long Length(FileInfo file)
    {
        try
        {
            return file.Length;
        }
        catch (IOException)
        {
            return 0; // Deleted meanwhile.
        }
    }

    private static string[] Lines(string file)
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

    private static Dictionary<string, long> Values(string file) => Lines(file)
        .Select(line => line.Split(' ', StringSplitOptions.RemoveEmptyEntries))
        .Where(parts => parts.Length > 1)
        .DistinctBy(parts => parts[0])
        .ToDictionary(parts => parts[0], parts => Number(parts[1]));

    private static long Number(string text) => long.TryParse(text, CultureInfo.InvariantCulture, out var number) ? number : 0;
}
