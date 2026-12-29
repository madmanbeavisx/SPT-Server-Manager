namespace Manager.Core.Host;

/// <summary>What this server uses. Null for what cannot be read here, or is not known yet. Sizes are in bytes.</summary>
/// <param name="Cpu">How busy the whole computer is, from 0 to 1.</param>
/// <param name="OwnMemory">Used by SPT and the manager together.</param>
/// <param name="SptSize">Profiles, server mods and SPT's logs.</param>
public sealed record Usage(
    double? Cpu, int Cores, long? OwnMemory, long? Memory, long? MemoryTotal,
    long? Disk, long? DiskTotal, long? SptSize, long? BackupsSize);

/// <summary>What the system says about the computer, and the sizes of the folders. Asking often costs little.</summary>
public sealed class UsageReader(ManagerPaths paths, TimeProvider time, IUsageSource source)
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
            var memory = source.Memory();
            var (disk, diskTotal) = Disk();
            return new Usage(_cpu, _cores, source.Own(), memory?.Used, memory?.Total, disk, diskTotal, _sizes?.Spt, _sizes?.Backups);
        }
    }

    /// <summary>Done when the sizes that the last <see cref="Read"/> asked for are known.</summary>
    internal Task Measuring => _measuring;

    private void MeasureCpu()
    {
        var now = time.GetUtcNow();
        if (_sample is { } recent && now - recent.At < ShortestSample) return;
        if (source.Cpu() is not var (busy, all, cores)) return;
        _cores = cores;
        if (_sample is { } last && all > last.All) _cpu = Math.Clamp((double)(busy - last.Busy) / (all - last.All), 0, 1);
        _sample = (busy, all, now);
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
}
