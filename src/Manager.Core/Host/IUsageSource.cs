using System.Diagnostics;
using Manager.Core.Server;

namespace Manager.Core.Host;

/// <summary>What a system says about the whole computer. Null for what cannot be read (Strategy).</summary>
public interface IUsageSource
{
    /// <summary>Counted since the computer started, in a unit of its own. How busy it is comes from two looks.</summary>
    (long Busy, long All, int Cores)? Cpu();

    /// <summary>In bytes.</summary>
    (long Used, long Total)? Memory();

    /// <summary>Used by SPT and the manager together, in bytes.</summary>
    long? Own();
}

public static class UsageSources
{
    /// <summary>Factory Method.</summary>
    /// <param name="own">See <see cref="OwnMemory"/>.</param>
    public static IUsageSource ForThisSystem(Func<long?> own) => OperatingSystem.IsWindows() ? new WindowsUsage(own) : new LinuxUsage(own);
}

/// <summary>Ways to tell how much memory SPT and the manager use.</summary>
public static class OwnMemory
{
    /// <summary>All of the container.</summary>
    public static Func<long?> OfContainer(string cgroup = "/sys/fs/cgroup") => () =>
    {
        if (LinuxFiles.Lines(Path.Combine(cgroup, "memory.current")) is not [var text, ..]) return null;
        // Files that Linux only keeps in memory while there is room do not count.
        return Math.Max(0, LinuxFiles.Number(text) - LinuxFiles.Values(Path.Combine(cgroup, "memory.stat")).GetValueOrDefault("inactive_file"));
    };

    /// <summary>This process and SPT's.</summary>
    public static Func<long?> OfProcesses(Func<Process?> spt) => () =>
    {
        using var self = Process.GetCurrentProcess();
        using var other = spt();
        return self.WorkingSet64 + Size(other);
    };

    private static long Size(Process? process)
    {
        try
        {
            return process?.WorkingSet64 ?? 0;
        }
        catch (InvalidOperationException)
        {
            return 0; // It has just ended.
        }
    }
}
