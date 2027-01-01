using System.Collections.Concurrent;
using System.ComponentModel;
using System.Diagnostics;
using System.Text;
using Manager.Core.Server;

namespace Manager.Core.Headless;

/// <summary>Runs clients as hidden programs on this computer, as the panel's own user (Strategy).</summary>
/// <param name="folderOf">The folder a client runs from.</param>
public sealed class WindowsPlace(Func<Guid, string> folderOf, string dataDir) : IHeadlessPlace
{
    private const string Program = "EscapeFromTarkov.exe";
    private const int LogBytes = 64 * 1024, LogLines = 200;

    private readonly ConcurrentDictionary<Guid, Running> _running = new();

    private sealed record Running(Process Process, WindowsJob? Job);

    public HeadlessPlaceKind Kind => HeadlessPlaceKind.Windows;

    public string? WhyNot => OperatingSystem.IsWindows() ? null : "Headless clients of this kind need a panel on Windows.";

    public ILaunchedProcess Start(HeadlessClient client, Uri spt)
    {
        if (!OperatingSystem.IsWindows()) throw new HeadlessRefusedException(WhyNot!);
        var folder = folderOf(client.Id);
        // The game reads its own settings with single quotes.
        var address = spt.GetLeftPart(UriPartial.Authority);
        var start = new ProcessStartInfo(Path.Combine(folder, Program),
        [
            "-batchmode", "-nographics", "-logfile", Path.Combine(folder, "unity.log"), $"-token={client.ProfileId}",
            $"-config={{'BackendUrl':'{address}','Version':'live','MatchingVersion':'live'}}",
        ]) { WorkingDirectory = folder, CreateNoWindow = true };
        LocalSptControl.HideOwnSettings(start);

        var process = ProcessLauncher.Launch(start);
        var job = new WindowsJob();
        job.Add(process);
        _running[client.Id] = new Running(process, job);
        Remember(client, process);
        var launched = new Launched(process);
        _ = launched.ReadOutputAsync(_ => { }); // Its log is a file. Unread output would make it wait.
        _ = EndRestAsync(launched, job);
        return launched;
    }

    public ILaunchedProcess? FindLeftover(HeadlessClient client)
    {
        if (Note(client).Find() is not { } process) return null;
        _running[client.Id] = new Running(process, null);
        return new Adopted(process);
    }

    public async Task EndAsync(HeadlessClient client, CancellationToken ct)
    {
        if (!_running.TryGetValue(client.Id, out var running)) return;
        if (OperatingSystem.IsWindows()) running.Job?.End();
        try
        {
            if (!running.Process.HasExited) running.Process.Kill(entireProcessTree: true);
        }
        catch (Exception e) when (e is Win32Exception or InvalidOperationException or AggregateException)
        {
            // It ended meanwhile, or the next line finds that it did not.
        }
        await running.Process.WaitForExitAsync(ct);
    }

    public IReadOnlyList<string> Log(HeadlessClient client)
    {
        var folder = folderOf(client.Id);
        var file = new[] { Path.Combine(folder, "BepInEx", "LogOutput.log"), Path.Combine(folder, "unity.log") }.FirstOrDefault(File.Exists);
        try
        {
            return file is null ? [] : Tail(file);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return [];
        }
    }

    private static List<string> Tail(string file)
    {
        using var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        var cut = stream.Length > LogBytes;
        if (cut) stream.Seek(-LogBytes, SeekOrigin.End);
        var lines = new StreamReader(stream, Encoding.UTF8).ReadToEnd().ReplaceLineEndings("\n").TrimEnd('\n').Split('\n');
        return lines.Skip(cut ? 1 : 0).TakeLast(LogLines).ToList(); // The first one may be half a line.
    }

    private RunningSpt Note(HeadlessClient client) => new(dataDir, $"headless-{client.Id:N}.json");

    private void Remember(HeadlessClient client, Process process)
    {
        try
        {
            Note(client).Write(process);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidOperationException or Win32Exception)
        {
            // It ended at once, or the disk is full. The client works without the note.
        }
    }

    private static async Task EndRestAsync(ILaunchedProcess process, WindowsJob job)
    {
        await process.Exited;
        if (OperatingSystem.IsWindows()) job.End();
    }
}
