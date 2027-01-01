using System.Diagnostics;
using System.Text.Json;

namespace Manager.Core.Server;

/// <summary>Remembers in a file which process SPT or a headless client is, for when the manager itself ends unexpectedly (Memento).</summary>
public sealed class RunningSpt(string dataDir, string fileName = "spt-process.json")
{
    // Linux gives the start time only roughly.
    private static readonly TimeSpan Tolerance = TimeSpan.FromSeconds(2);
    private static readonly JsonSerializerOptions Format = new(JsonSerializerDefaults.Web);

    private sealed record Saved(int Id, DateTimeOffset Started);

    private string FileName => Path.Combine(dataDir, fileName);

    public void Write(Process process)
    {
        Directory.CreateDirectory(dataDir);
        ConfigFiles.Replace(FileName, JsonSerializer.SerializeToUtf8Bytes(new Saved(process.Id, process.StartTime.ToUniversalTime()), Format));
    }

    /// <summary>The SPT from before, if it still runs. The start time counts too, because numbers are used again.</summary>
    public Process? Find()
    {
        try
        {
            if (!File.Exists(FileName) || JsonSerializer.Deserialize<Saved>(File.ReadAllBytes(FileName), Format) is not { } saved) return null;
            var process = Process.GetProcessById(saved.Id);
            if (!process.HasExited && (process.StartTime.ToUniversalTime() - saved.Started).Duration() < Tolerance) return process;
            process.Dispose();
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException or ArgumentException
            or InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            // There is none, or one of somebody else.
        }
        return null;
    }
}

/// <summary>Adds to a control that SPT is found again after a crash of the manager (Decorator).</summary>
public sealed class RememberedSptControl(LocalSptControl inner, RunningSpt running) : ISptControl
{
    public ILaunchedProcess Start()
    {
        var process = inner.Start();
        try
        {
            using var spt = Process.GetProcessById(process.Id);
            running.Write(spt);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException
            or InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            // It ended at once, or the disk is full. SPT itself works without the note.
        }
        return process;
    }

    public ILaunchedProcess? FindLeftover() => running.Find() is { } process ? inner.Adopt(process) : null;

    public Task AskToStopAsync(CancellationToken giveUp) => inner.AskToStopAsync(giveUp);

    public Task KillAsync(CancellationToken giveUp) => inner.KillAsync(giveUp);
}

public static class SptControls
{
    /// <summary>For SPT without a container (Factory Method).</summary>
    public static LocalSptControl ForThisSystem(SptProgram program, OwnProgram self, LogBuffer log) =>
        OperatingSystem.IsWindows() ? new WindowsSptControl(program, self, log)
        : OperatingSystem.IsLinux() ? new LinuxSptControl(program, log)
        : throw new PlatformNotSupportedException("The manager runs on Windows and Linux.");
}
