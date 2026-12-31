using Manager.Core;
using Manager.Core.Archives;
using Manager.Core.Install;
using Manager.Core.Mods;
using Manager.Core.Server;
using Manager.Core.Updates;

namespace Manager.Web;

/// <summary>Closes the panel, and has the program without Docker start it again.</summary>
internal sealed class ProgramRestart(IHostApplicationLifetime lifetime)
{
    private volatile bool _asked;

    public bool Asked => _asked;

    /// <summary>Does nothing if the panel closes already, because the user wants that.</summary>
    public void Ask()
    {
        if (lifetime.ApplicationStopping.IsCancellationRequested) return;
        _asked = true;
        // Wait for startup to finish before stopping, so the host is not disposed mid-StartServer.
        lifetime.ApplicationStarted.Register(() =>
        {
            if (!lifetime.ApplicationStopping.IsCancellationRequested) lifetime.StopApplication();
        });
    }
}

/// <summary>Brings the manager's own SPT to the version it was tested with, when the user wants that.</summary>
internal sealed class SptUpdates(
    SptUpdate update, ManagerSettings settings, OperationGate gate, StartGuard guard, ChangeReport report, IServerProcess server, ProgramRestart restart)
{
    /// <summary>Gets the new SPT ready while the old one runs. The folders change places when the panel is closed.</summary>
    public void Begin()
    {
        var operation = Operation.SptUpdate();
        _ = gate.Begin(operation, () =>
        {
            if (settings.NewerSpt is null) throw RefusedException.Conflict("There is no newer SPT for this panel.");
            guard.RefuseWhileUndoIsUnfinished();
            gate.LastError = null;
            operation.Step = "Getting ready to update SPT";
        }, async ct =>
        {
            if (await report.RunAsync(
                    () => update.PrepareAsync(settings.SptVersion, settings.NewerSpt!, progress => operation.Step = Text(progress), ct),
                    before: "SPT was not updated. "))
                restart.Ask();
        });
    }

    /// <summary>What happened to the last update, once.</summary>
    public string? TakeMessage() => update.TakeMessage();

    public bool IsTrying => update.IsTrying;

    /// <summary>Whether what was there before the new SPT is still to be backed up.</summary>
    public bool NeedsBackup => update.Backup is null;

    public void RememberBackup(string backup) => update.RememberBackup(backup);

    /// <summary>Call when it is known whether SPT runs. Goes back to the old one if not.</summary>
    /// <param name="trouble">Null if it runs.</param>
    public void End(string? trouble)
    {
        if (!update.IsTrying) return;
        if (trouble is null)
        {
            update.Finish();
            return;
        }
        update.Fail(server.RejectionReason is { } reason ? $"SPT says: {reason}" : gate.LastError ?? "It did not start properly. Its log files in user/logs say why.");
        restart.Ask();
    }

    private static string Text(InstallProgress progress) =>
        progress.Total > 0 ? $"{progress.Step} ({100 * progress.Done / progress.Total}%)" : progress.Step;

    public static SptSource Source(string dataDir) => new(TestedPair.Current.SptFile!, new SptDownload(SptDownload.CreateClient()),
        new SptUnpacker(new SevenZipArchiveReader(SptUnpacker.MaxBytes)), dataDir);

    public static SptUpdate Create(ManagerPaths paths, SptSource source, TimeProvider time, Func<string, bool>? isRunning = null) =>
        new(paths, source, new BackupService(paths, time), isRunning ?? SptRunning.In, FreeSpace);

    public static long FreeSpace(string folder)
    {
        while (!Directory.Exists(folder)) folder = Path.GetDirectoryName(folder)!;
        return new DriveInfo(OperatingSystem.IsWindows() ? Path.GetPathRoot(folder)! : folder).AvailableFreeSpace;
    }
}
