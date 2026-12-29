using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Microsoft.Win32.SafeHandles;

namespace Manager.Core.Server;

/// <summary>
/// SPT has a hidden console of its own, so that closing the manager's window does not end it before it is asked to
/// (Strategy).
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class WindowsSptControl(SptProgram program, OwnProgram self, LogBuffer log) : LocalSptControl(program, log)
{
    private WindowsJob? _job;

    protected override ProcessStartInfo Prepare(SptProgram program) =>
        new(program.File) { CreateNoWindow = true, CreateNewProcessGroup = true };

    protected override void Started(Process spt)
    {
        _job?.Dispose();
        _job = new WindowsJob();
        _job.Add(spt);
    }

    protected override async Task AskAsync(Process spt, CancellationToken giveUp)
    {
        var start = new ProcessStartInfo(self.File, [.. self.Args, BreakSender.Argument, spt.Id.ToString()])
        {
            UseShellExecute = false, CreateNoWindow = true,
        };
        using var sender = Process.Start(start) ?? throw new InvalidOperationException("the helper did not start.");
        try
        {
            await sender.WaitForExitAsync(giveUp);
        }
        catch (OperationCanceledException)
        {
            sender.Kill();
            throw;
        }
        if (sender.ExitCode != 0) throw new Win32Exception(sender.ExitCode);
    }

    protected override void EndAll(Process spt)
    {
        _job?.End();
        if (!spt.HasExited) spt.Kill(entireProcessTree: true); // One that was taken over may not be in the job.
    }
}

/// <summary>
/// Sends Ctrl+Break to SPT. Only a program on the same console can, so this runs as a short process of its own that
/// moves to SPT's console. The manager would lose its own window.
/// </summary>
public static class BreakSender
{
    public const string Argument = "--send-break";

    /// <summary>Returns 0, or the number of Windows' error.</summary>
    public static int Run(string processId)
    {
        const uint ctrlBreak = 1;
        if (!OperatingSystem.IsWindows() || !uint.TryParse(processId, out var id) || id == 0) return 87; // Wrong parameter.
        FreeConsole();
        return AttachConsole(id) && GenerateConsoleCtrlEvent(ctrlBreak, id) ? 0 : Math.Max(1, Marshal.GetLastPInvokeError());
    }

    [DllImport("kernel32.dll")]
    private static extern bool FreeConsole();

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool AttachConsole(uint processId);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GenerateConsoleCtrlEvent(uint signal, uint processGroup);
}

/// <summary>Programs that can be ended together. Closing this does not end them.</summary>
[SupportedOSPlatform("windows")]
internal sealed class WindowsJob : IDisposable
{
    private readonly SafeJobHandle _handle = CreateJobObject(0, null);

    /// <summary>What the program starts from now on belongs to it too.</summary>
    public void Add(Process process)
    {
        try
        {
            AssignProcessToJobObject(_handle, process.SafeHandle);
        }
        catch (InvalidOperationException)
        {
            // It has ended already.
        }
    }

    public void End()
    {
        if (!_handle.IsClosed) TerminateJobObject(_handle, 1);
    }

    public void Dispose() => _handle.Dispose();

    private sealed class SafeJobHandle() : SafeHandleZeroOrMinusOneIsInvalid(ownsHandle: true)
    {
        protected override bool ReleaseHandle() => CloseHandle(handle);
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeJobHandle CreateJobObject(nint security, string? name);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool AssignProcessToJobObject(SafeJobHandle job, SafeProcessHandle process);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool TerminateJobObject(SafeJobHandle job, uint exitCode);

    [DllImport("kernel32.dll")]
    private static extern bool CloseHandle(nint handle);
}
