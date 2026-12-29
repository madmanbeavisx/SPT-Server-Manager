using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace Manager.Core.Server;

/// <summary>SPT leads a process group of its own, so that Ctrl+C in the manager's terminal does not reach it (Strategy).</summary>
[SupportedOSPlatform("linux")]
public sealed class LinuxSptControl(SptProgram program, LogBuffer log) : LocalSptControl(program, log)
{
    private const int Terminate = 15, KillNow = 9, NoSuchProcess = 3;

    protected override ProcessStartInfo Prepare(SptProgram program)
    {
        // SPT's archive is made on Windows, which does not know this mark.
        var mode = File.GetUnixFileMode(program.File);
        if (!mode.HasFlag(UnixFileMode.UserExecute)) File.SetUnixFileMode(program.File, mode | UnixFileMode.UserExecute);
        return new ProcessStartInfo("setsid", [program.File]); // Becomes SPT, so the number stays the same.
    }

    protected override Task AskAsync(Process spt, CancellationToken giveUp)
    {
        Send(spt, Terminate);
        return Task.CompletedTask;
    }

    protected override void EndAll(Process spt) => Send(spt, KillNow);

    private static void Send(Process spt, int signal)
    {
        if (Kill(-spt.Id, signal) != 0 && Marshal.GetLastPInvokeError() is not NoSuchProcess and var error) throw new Win32Exception(error);
    }

    [DllImport("libc.so.6", EntryPoint = "kill", SetLastError = true)]
    private static extern int Kill(int process, int signal);
}
