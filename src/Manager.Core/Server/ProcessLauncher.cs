using System.Diagnostics;
using System.Text;

namespace Manager.Core.Server;

/// <summary>Starts programs, so that SPT can be replaced in tests (Adapter).</summary>
public interface IProcessLauncher
{
    ILaunchedProcess Start(string file, params string[] args);
}

public interface ILaunchedProcess
{
    int Id { get; }

    /// <summary>The exit code, once the process has ended.</summary>
    Task<int> Exited { get; }

    /// <summary>
    /// Ends the process and what it started, as far as this user may. Does nothing if it has ended.
    /// </summary>
    void Kill();

    /// <summary>
    /// Gives every line of both output streams to <paramref name="line"/>, from two threads at once, and ends
    /// when the streams close. Call it once, right after the start.
    /// </summary>
    Task ReadOutputAsync(Action<string> line);
}

/// <summary>Real programs, with no input and without the manager's password (Adapter).</summary>
public sealed class ProcessLauncher : IProcessLauncher
{
    public ILaunchedProcess Start(string file, params string[] args)
    {
        var start = new ProcessStartInfo(file, args);
        start.Environment.Remove("MANAGER_PASSWORD");
        return new Launched(Launch(start));
    }

    /// <summary>Starts a program with no input, whose output is read as UTF-8.</summary>
    internal static Process Launch(ProcessStartInfo start)
    {
        start.UseShellExecute = false;
        start.RedirectStandardInput = start.RedirectStandardOutput = start.RedirectStandardError = true;
        start.StandardOutputEncoding = start.StandardErrorEncoding = Encoding.UTF8;
        var process = Process.Start(start) ?? throw new InvalidOperationException($"{start.FileName} did not start.");
        // After a fatal error SPT waits for a key press. With no input it ends instead.
        process.StandardInput.Close();
        return process;
    }
}

/// <summary>A process that the manager started (Adapter).</summary>
internal sealed class Launched(Process process) : ILaunchedProcess
{
    /// <summary>Longer lines are cut here, so that endless output without line ends cannot fill the memory.</summary>
    private const int MaxLine = 8192;

    public int Id { get; } = process.Id;

    public Task<int> Exited { get; } = ExitCodeAsync(process);

    public void Kill()
    {
        try
        {
            process.Kill(entireProcessTree: true);
        }
        catch (Exception e) when (e is System.ComponentModel.Win32Exception or InvalidOperationException or AggregateException)
        {
            // Part of the tree runs as root, which only root may end.
        }
    }

    public Task ReadOutputAsync(Action<string> line) =>
        Task.WhenAll(ReadAsync(process.StandardOutput, line), ReadAsync(process.StandardError, line));

    private static async Task<int> ExitCodeAsync(Process process)
    {
        await process.WaitForExitAsync();
        return process.ExitCode;
    }

    private static async Task ReadAsync(StreamReader reader, Action<string> line)
    {
        var buffer = new char[4096];
        var text = new StringBuilder();
        int read;
        while ((read = await reader.ReadAsync(buffer)) > 0)
            for (var i = 0; i < read; i++)
            {
                var c = buffer[i];
                if (c == '\n')
                {
                    line(text.ToString());
                    text.Clear();
                }
                else if (text.Length < MaxLine)
                    text.Append(c);
            }
        if (text.Length > 0) line(text.ToString());
    }
    }

/// <summary>A process of an earlier run of the manager, whose output cannot be read any more (Adapter).</summary>
internal sealed class Adopted(Process process) : ILaunchedProcess
{
    public int Id { get; } = process.Id;

    public Task<int> Exited { get; } = ExitCodeAsync(process);

    public void Kill() => new Launched(process).Kill();

    public Task ReadOutputAsync(Action<string> line) => Task.CompletedTask;

    private static async Task<int> ExitCodeAsync(Process process)
    {
        await process.WaitForExitAsync();
        return 0; // Only told to the one who started it.
    }
}
