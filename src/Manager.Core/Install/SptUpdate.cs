using System.Text.Json;
using Manager.Core.Mods;
using Manager.Core.Server;

namespace Manager.Core.Install;

/// <summary>
/// Replaces the manager's own SPT with a newer one, and goes back if that does not run. What is to be done is in a file,
/// and every step can be done again, so that it can be cut off anywhere (Memento).
/// </summary>
/// <param name="isRunning">Whether an SPT runs from this folder.</param>
/// <param name="freeSpace">How many bytes are free where a folder is.</param>
public sealed class SptUpdate(
    ManagerPaths paths, SptSource source, BackupService backups, Func<string, bool> isRunning, Func<string, long> freeSpace,
    Func<string, string, Task>? move = null)
{
    private enum Step { Prepared, Trying, Undoing, Undone }

    /// <param name="Backup">From before the new SPT ran. Null if it never did.</param>
    private sealed record Plan(Step Step, string From, string To, string? Backup = null, string? Reason = null);

    private readonly Func<string, string, Task> _move = move ?? ((from, to) => Folders.MoveAsync(from, to));

    private string FileName => Path.Combine(paths.DataDir, "spt-update.json");
    private string New => paths.SptDir + ".new";
    private string Old => paths.SptDir + ".old";
    private string[] Swapped => [paths.SptDir, OriginalConfigs.Folder(paths.DataDir)];

    /// <summary>Whether a new SPT is in place that has not proven itself.</summary>
    public bool IsTrying => Load()?.Step == Step.Trying;

    public string? Backup => Load()?.Backup;

    /// <summary>Gets the new SPT ready next to the old one, which may run meanwhile.</summary>
    public async Task PrepareAsync(string from, string to, Action<InstallProgress> progress, CancellationToken ct)
    {
        // The one from before the last update. It was only kept for hand work.
        if (Directory.Exists(Path.Combine(Old, "user")))
            throw new InstallFailedException($"{Old} has a \"user\" folder, so somebody has used that SPT since. Move the folder away if you need it, or delete it.");
        foreach (var folder in Swapped) Folders.Delete(folder + ".old");
        if (freeSpace(paths.SptDir) < NewSpt.NeededBytes)
            throw new InstallFailedException($"The new SPT needs {NewSpt.NeededBytes / 1024 / 1024 / 1024} GB of free space, and there is less.");
        await source.PutAsync(New, progress, ct);
        Folders.Delete(Path.Combine(New, "user")); // The one that is there moves over.
        var configs = OriginalConfigs.Folder(paths.DataDir) + ".new";
        Folders.Delete(configs);
        Folders.Copy(Path.Combine(New, "SPT_Data", "configs"), configs);
        Save(new Plan(Step.Prepared, from, to));
    }

    /// <summary>Does what is to be done while nothing runs. Call it before every start.</summary>
    public async Task RecoverAsync()
    {
        if (Load() is not { Step: Step.Prepared or Step.Undoing } plan) return;
        if (isRunning(paths.SptDir))
            throw new InstallFailedException("SPT is still running, or another program uses its port, so its update cannot go on. Close it, then start this program again.");
        if (plan.Step == Step.Prepared)
        {
            try
            {
                await ForwardAsync();
                Save(plan with { Step = Step.Trying });
                return;
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                Save(plan = plan with { Step = Step.Undoing, Reason = e.Message });
            }
        }
        try
        {
            await BackAsync(plan);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            throw new InstallFailedException(
                $"SPT {plan.From} could not be put back: {e.Message} Close programs that use {paths.SptDir}, then start this program again."
                + (plan.Backup is null ? "" : $" The profiles and mods from before are in {plan.Backup}."), e);
        }
        Save(plan with { Step = Step.Undone });
    }

    /// <summary>Only the first one counts: later ones may hold what the new SPT wrote.</summary>
    public void RememberBackup(string backup)
    {
        if (Load() is { Backup: null } plan) Save(plan with { Backup = backup });
    }

    /// <summary>The new SPT runs. The old one stays until the next update.</summary>
    public void Finish()
    {
        if (IsTrying) File.Delete(FileName);
    }

    /// <summary>For a new setup: what is there now counts from here on, and nothing is undone any more.</summary>
    public async Task SettleAsync()
    {
        await RecoverAsync();
        if (Load() is not null) File.Delete(FileName);
    }

    /// <summary>The new SPT does not run. The next <see cref="RecoverAsync"/> goes back.</summary>
    public void Fail(string reason)
    {
        if (Load() is { Step: Step.Trying } plan) Save(plan with { Step = Step.Undoing, Reason = reason });
    }

    /// <summary>What to tell after going back, once.</summary>
    public string? TakeMessage()
    {
        if (Load() is not { Step: Step.Undone } plan) return null;
        File.Delete(FileName);
        return $"SPT could not be updated to {plan.To}, so {plan.From} is back. {plan.Reason}"
            + (plan.Backup is null ? "" : $" The profiles are the ones from before the update. Those of {plan.To} are in {ProfilesAfter(plan.Backup)}.");
    }

    private async Task ForwardAsync()
    {
        if (Directory.Exists(New)) await MoveUserAsync(paths.SptDir, New);
        foreach (var live in Swapped)
        {
            if (!Directory.Exists(live + ".new")) continue; // Done already.
            if (Directory.Exists(live)) await _move(live, live + ".old");
            await _move(live + ".new", live);
        }
    }

    // From wherever the way forward has stopped.
    private async Task BackAsync(Plan plan)
    {
        await MoveUserAsync(
            Directory.Exists(New) ? New : paths.SptDir,
            Directory.Exists(Old) ? Old : paths.SptDir);
        foreach (var live in Swapped)
        {
            if (Directory.Exists(live + ".old"))
            {
                if (Directory.Exists(live)) await _move(live, live + ".new");
                await _move(live + ".old", live);
            }
        }
        if (plan.Backup is { } backup)
        {
            await Folders.PatientlyAsync(() => backups.Restore(backup, clientOnly: false));
            await RestoreProfilesAsync(backup);
        }
        try
        {
            foreach (var live in Swapped) Folders.Delete(live + ".new");
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // The old SPT is complete. The next update deletes the rest.
        }
    }

    private async Task MoveUserAsync(string from, string to)
    {
        var (source, target) = (Path.Combine(from, "user"), Path.Combine(to, "user"));
        if (from != to && Directory.Exists(source) && !Directory.Exists(target)) await _move(source, target);
    }

    private async Task RestoreProfilesAsync(string backup)
    {
        var fresh = paths.Profiles + ".restore";
        LinkSafeFiles.Delete(fresh);
        LinkSafeFiles.CopyContents(Path.Combine(backup, "profiles"), fresh);
        if (!Directory.Exists(ProfilesAfter(backup)))
        {
            if (Directory.Exists(paths.Profiles)) await _move(paths.Profiles, ProfilesAfter(backup));
        }
        else LinkSafeFiles.Delete(paths.Profiles); // From the backup too, by a run that was cut off.
        await _move(fresh, paths.Profiles);
    }

    private static string ProfilesAfter(string backup) => Path.Combine(backup, "profiles-after");

    private Plan? Load()
    {
        try
        {
            return JsonSerializer.Deserialize<Plan>(File.ReadAllBytes(FileName));
        }
        catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException)
        {
            return null;
        }
        catch (JsonException e)
        {
            throw new InstallFailedException($"{FileName} cannot be read, so it is not known how far the update of SPT got.", e);
        }
    }

    private void Save(Plan plan) => ConfigFiles.Replace(FileName, JsonSerializer.SerializeToUtf8Bytes(plan));
}
