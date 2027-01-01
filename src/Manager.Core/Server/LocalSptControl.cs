using System.ComponentModel;
using System.Diagnostics;

namespace Manager.Core.Server;

/// <param name="SptDir">The folder with SPT's server program.</param>
/// <param name="DotnetDir">The .NET that SPT is to use, or null for the one on this computer.</param>
public sealed record SptProgram(string SptDir, string? DotnetDir)
{
    public static string Name => OperatingSystem.IsWindows() ? "SPT.Server.exe" : "SPT.Server.Linux";

    public string File => Path.Combine(SptDir, Name);
}

/// <summary>How to start the manager's own program again, for a job that needs a process of its own.</summary>
public sealed record OwnProgram(string File, IReadOnlyList<string> Args)
{
    public static OwnProgram Current
    {
        get
        {
            var file = Environment.ProcessPath ?? throw new InvalidOperationException("The manager's own program is not known.");
            return Path.GetFileNameWithoutExtension(file).Equals("dotnet", StringComparison.OrdinalIgnoreCase)
                ? new OwnProgram(file, [Environment.GetCommandLineArgs()[0]])
                : new OwnProgram(file, []);
        }
    }
}

/// <summary>Runs SPT without a container, as the manager's own user (Template Method).</summary>
public abstract class LocalSptControl(SptProgram program, LogBuffer log) : ISptControl
{
    // ASPNETCORE_ settings would change SPT's web server too.
    private static readonly string[] OwnSettings = ["MANAGER_", "ASPNETCORE_", "DOTNET_"];

    private Process? _spt;

    public ILaunchedProcess Start()
    {
        if (!File.Exists(program.File)) throw new FileNotFoundException($"{program.File} is missing.");
        var start = Prepare(program);
        start.WorkingDirectory = program.SptDir;
        HideOwnSettings(start);
        if (program.DotnetDir is not null) start.Environment["DOTNET_ROOT"] = program.DotnetDir;

        var process = ProcessLauncher.Launch(start);
        Follow(process);
        return new Launched(process);
    }

    /// <summary>Takes over an SPT that an earlier run of the manager started.</summary>
    public ILaunchedProcess Adopt(Process process)
    {
        Follow(process);
        return new Adopted(process);
    }

    public async Task AskToStopAsync(CancellationToken giveUp)
    {
        if (_spt is not { } spt) return;
        try
        {
            await AskAsync(spt, giveUp);
        }
        catch (OperationCanceledException)
        {
            log.AddFromManager("Asking SPT to stop took too long.");
        }
        catch (Exception e)
        {
            log.AddFromManager($"SPT could not be asked to stop: {e.Message}");
        }
    }

    public Task KillAsync(CancellationToken giveUp)
    {
        if (_spt is not { } spt) return Task.CompletedTask;
        try
        {
            EndAll(spt);
        }
        catch (Exception e)
        {
            log.AddFromManager($"SPT could not be ended: {e.Message}");
        }
        return Task.CompletedTask;
    }

    protected abstract ProcessStartInfo Prepare(SptProgram program);

    /// <summary>Called right after the start.</summary>
    protected virtual void Started(Process spt) { }

    protected abstract Task AskAsync(Process spt, CancellationToken giveUp);

    /// <summary>Ends SPT and everything it started. SPT itself may have ended already.</summary>
    protected abstract void EndAll(Process spt);

    private void Follow(Process process)
    {
        _spt = process;
        Started(process);
        _ = EndRestAsync(process);
    }

    // What a mod started must not outlive SPT, or it could hold files and the port.
    private async Task EndRestAsync(Process process)
    {
        try
        {
            await process.WaitForExitAsync();
            EndAll(process);
        }
        catch (Exception e) when (e is Win32Exception or InvalidOperationException)
        {
            // There is nothing left.
        }
    }

    internal static void HideOwnSettings(ProcessStartInfo start)
    {
        foreach (var name in start.Environment.Keys.Where(IsOwn).ToList()) start.Environment.Remove(name);
    }

    private static bool IsOwn(string name) => OwnSettings.Any(own => name.StartsWith(own, StringComparison.OrdinalIgnoreCase));
}
