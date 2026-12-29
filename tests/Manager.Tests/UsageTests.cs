using System.Diagnostics;
using Manager.Core;
using Manager.Core.Host;

namespace Manager.Tests;

public sealed class UsageTests : IDisposable
{
    private readonly string _temp = Directory.CreateTempSubdirectory("usage-tests-").FullName;
    private readonly FakeTime _time = new();

    public void Dispose() => Directory.Delete(_temp, true);

    private void Write(string file, string text)
    {
        var path = Path.Combine(_temp, file);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, text);
    }

    private UsageReader Reader() => new(
        new ManagerPaths(Path.Combine(_temp, "spt"), Path.Combine(_temp, "data")), _time,
        new LinuxUsage(OwnMemory.OfContainer(Path.Combine(_temp, "cgroup")), Path.Combine(_temp, "proc")));

    [Fact]
    public void Cpu_is_what_happened_between_two_looks()
    {
        Write("proc/stat", "cpu  100 0 100 700 100 0 0 0 50 0\ncpu0 1 1\ncpu1 1 1\nintr 5\n");
        var reader = Reader();
        Assert.Null(reader.Read().Cpu);

        Write("proc/stat", "cpu  150 0 125 800 125 0 0 0 90 0\ncpu0 1 1\ncpu1 1 1\nintr 5\n");
        Assert.Null(reader.Read().Cpu); // Too soon to tell.
        _time.Advance(TimeSpan.FromSeconds(5));
        var usage = reader.Read();
        Assert.Equal((0.375, 2), (usage.Cpu, usage.Cores)); // 75 of 200.
    }

    [Fact]
    public void Memory_leaves_out_what_Linux_can_free()
    {
        Write("proc/meminfo", "MemTotal:       1000 kB\nMemFree:         100 kB\nMemAvailable:    600 kB\n");
        Write("cgroup/memory.current", "5000\n");
        Write("cgroup/memory.stat", "anon 3000\ninactive_file 1500\n");
        var usage = Reader().Read();
        Assert.Equal((400 * 1024, 1000 * 1024, 3500), (usage.Memory, usage.MemoryTotal, usage.OwnMemory));
    }

    [Fact]
    public async Task Sizes_are_added_up_in_the_background()
    {
        Write("spt/user/profiles/a.json", "12345");
        Write("spt/user/mods/b/c.dll", "123");
        Write("data/backups/1/d", "12");
        var reader = Reader();
        reader.Read();
        await reader.Measuring;
        var usage = reader.Read();
        Assert.Equal((8, 2), (usage.SptSize, usage.BackupsSize));
        Assert.True(usage.Disk > 0 && usage.Disk <= usage.DiskTotal);
    }

    [Fact]
    public async Task This_computer_gives_believable_numbers()
    {
        var reader = new UsageReader(new ManagerPaths(Path.Combine(_temp, "spt"), Path.Combine(_temp, "data")), TimeProvider.System,
            UsageSources.ForThisSystem(OwnMemory.OfProcesses(() => null)));
        reader.Read();
        await Task.Delay(1100);

        var usage = reader.Read();

        Assert.InRange(usage.Cpu!.Value, 0, 1);
        Assert.Equal(Environment.ProcessorCount, usage.Cores);
        Assert.InRange(usage.MemoryTotal!.Value, 1L << 29, 1L << 46);
        Assert.InRange(usage.Memory!.Value, 1L << 26, usage.MemoryTotal.Value);
        Assert.InRange(usage.OwnMemory!.Value, 1L << 22, usage.Memory.Value);
    }

    [Fact]
    public void Own_memory_includes_SPT()
    {
        using var other = Process.GetCurrentProcess();
        var (alone, both) = (OwnMemory.OfProcesses(() => null)(), OwnMemory.OfProcesses(() => Process.GetProcessById(other.Id))());
        Assert.InRange((double)both!.Value / alone!.Value, 1.5, 2.5);
    }

    [Fact]
    public void What_cannot_be_read_is_unknown()
    {
        var usage = Reader().Read();
        Assert.Equal((null, null, null, null), (usage.Cpu, usage.Memory, usage.MemoryTotal, usage.OwnMemory));
    }
}
