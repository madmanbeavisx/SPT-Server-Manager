using Manager.Core.Archives;
using Manager.Core.Forge;
using Manager.Core.Server;

namespace Manager.Core.Mods;

/// <summary>
/// Applies one plan at a time: download and check, stop SPT, back up, swap the files, start SPT. If that fails,
/// the previous mods are put back. Keep one instance. Its properties can be read from any thread.
/// </summary>
public class ChangeRunner(
    ManagerPaths paths, IForgeClient forge, ModArchive archives, IModFiles files, IModStore store,
    IServerProcess server, BackupService backups, IModsChanged changed)
{
    private const string Starting = "Starting SPT";
    private const string Undoing = "Putting the previous mods back";
    private const string Unchanged = "No mods were changed.";
    private const string Changed = "The mods were changed.";
    private const string Restored = "The previous mods are back.";

    private readonly ChangeJournal _journal = new(paths);
    private int _busy;
    private volatile string? _step;
    private volatile string? _lastError;

    public bool Busy => Volatile.Read(ref _busy) != 0;

    /// <summary>What is being done right now, or null.</summary>
    public string? Step => _step;

    /// <summary>
    /// What went wrong with the last change, or null. Says what happened to the mods, and what SPT was doing then.
    /// </summary>
    public string? LastError => _lastError;

    /// <summary>
    /// Whether the last change still has to be undone (change.json exists while no change runs). SPT must not be
    /// started then, because the mods may be half changed. A restart of the manager tries the undo again.
    /// </summary>
    // Asked again last, because a change may have begun in between.
    public bool UndoUnfinished => !Busy && _journal.Exists && !Busy;

    /// <summary>
    /// Returns when the change is done. Throws if it was not made or was undone, with the text that is also in
    /// <see cref="LastError"/>; an <see cref="InvalidOperationException"/> means another change is running.
    /// Cancel only when the manager closes: a change that has begun is then undone at the next start.
    /// </summary>
    /// <param name="start">Start SPT with the change although it is stopped. Trouble then undoes the change too.</param>
    public async Task ApplyAsync(ChangePlan plan, CancellationToken ct, bool start = false)
    {
        Enter();
        var spt = new ServerPause(server, start);
        var mods = new Outcome { Text = Unchanged };
        try
        {
            _lastError = null;
            // Copying and unpacking take long and must not hold up the caller.
            await Task.Run(() => RunAsync(plan, spt, mods, ct), CancellationToken.None);
        }
        catch (Exception e)
        {
            var text = _lastError = Describe(e.Message, mods.Text, spt.Status);
            if (e is OperationCanceledException) throw new OperationCanceledException(text, e, ct);
            throw new ChangeFailedException(text, e) { ModsChanged = mods.Text == Changed };
        }
        finally
        {
            Leave();
        }
    }

    /// <summary>
    /// Undoes a change that was cut off. Call at startup, before SPT starts. Throws if the previous mods cannot be
    /// put back; SPT must not be started then.
    /// </summary>
    public void RecoverInterrupted()
    {
        const string interrupted = "A mod change was interrupted.";
        Enter();
        try
        {
            if (!_journal.Exists)
            {
                backups.DeleteLeftovers();
                return;
            }
            _step = Undoing;
            ModSwap? swap = null;
            try
            {
                swap = Swap(_journal.Read());
                swap.Undo();
            }
            catch (Exception e)
            {
                var text = _lastError = Describe(interrupted, NotRestored(e, swap?.Backup ?? paths.Backups), new ServerPause(server).Status);
                throw new ChangeFailedException(text, e);
            }
            // This stays on the page after SPT was started, so it says how things were.
            _lastError = Describe(interrupted, AfterUndo(swap), "SPT was not running yet.");
        }
        finally
        {
            Leave();
        }
    }

    private async Task RunAsync(ChangePlan plan, ServerPause spt, Outcome mods, CancellationToken ct)
    {
        // A second change.json would make the first change impossible to undo.
        if (_journal.Exists)
            throw new ChangeFailedException(
                $"The last change is not undone yet. The backup is in {_journal.Read().Backup}. Restart the manager to try again.");

        ModSwap swap;
        List<PreparedChange> changes;
        bool clientOnly;
        try
        {
            changes = await PrepareAsync(plan, ct);
            ct.ThrowIfCancellationRequested();
            clientOnly = changes.All(c => c.ClientOnly);
            if (!clientOnly)
            {
                _step = "Stopping SPT";
                if (!await spt.StopAsync(ct)) throw new ChangeFailedException("SPT did not stop.");
            }
            swap = await BackUpAsync(clientOnly, spt, ct);
        }
        catch (OperationCanceledException e)
        {
            throw new OperationCanceledException("The change was cancelled.", e, ct);
        }

        try
        {
            swap.Execute(changes, step => _step = step, ct);
            if (spt.WasRunning) _step = Starting;
            if (!await spt.StartAgainAsync(ct))
                throw new ChangeFailedException(spt.ModsRejected
                    ? "SPT does not accept the changed mods, and would run without any mod. "
                        + (spt.RejectionReason is { } reason ? $"SPT says: {reason}" : "The log says why.")
                    : "SPT did not start with the changed mods.");
        }
        catch (Exception e) when (ct.IsCancellationRequested)
        {
            mods.Text = "The next start undoes it."; // Because change.json is still there.
            throw new OperationCanceledException("The manager closed during the change.", e, ct);
        }
        catch (Exception)
        {
            await UndoAsync(swap, clientOnly, spt, mods, ct);
            throw;
        }

        mods.Text = Changed;
        var notes = new List<string>();
        if (Trouble(swap.Finish) is { } trouble)
        {
            notes.Add(trouble);
            mods.Text = "The mods were changed, but the next start will undo that.";
        }
        if (PackTrouble() is { } packTrouble) notes.Add(packTrouble);
        if (notes.Count > 0) throw new ChangeFailedException(string.Join(' ', notes));
    }

    /// <summary>Downloads and checks everything while SPT still runs.</summary>
    private async Task<List<PreparedChange>> PrepareAsync(ChangePlan plan, CancellationToken ct)
    {
        var installed = store.Load();
        var prepared = new List<PreparedChange>();
        foreach (var change in plan.Changes)
        {
            var previous = installed.FirstOrDefault(m => m.ModId == change.ModId);
            var hadServerFiles = previous?.ServerFiles.Count > 0;
            if (change.Kind == ChangeKind.Remove)
            {
                if (previous is null) throw new ModRefusedException($"{change.Name} is not installed.");
                prepared.Add(new PreparedChange(change, null, previous, !hadServerFiles));
                continue;
            }

            var archive = await DownloadAsync(change, ct);
            _step = $"Checking {change.Name}";
            var layout = Inspect(change, archive);
            prepared.Add(new PreparedChange(change, archive, previous, !hadServerFiles && layout.Server.Count == 0));
        }
        return prepared;
    }

    private async Task<string> DownloadAsync(ModChange change, CancellationToken ct)
    {
        var version = change.Version ?? throw new ModRefusedException($"{change.Name} has no version to install.");
        if (change.Upload is { } upload)
            return File.Exists(upload.File) ? upload.File : throw new ModRefusedException($"The upload of {change.Name} is gone. Upload it again.");
        _step = $"Downloading {change.Name}";
        try
        {
            return await forge.DownloadAsync(change.ModId, version, ct);
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            throw new ChangeFailedException($"Downloading {change.Name} failed: {e.Message}", e);
        }
    }

    private ModLayout Inspect(ModChange change, string archive)
    {
        try
        {
            return archives.Inspect(archive);
        }
        catch (ModRefusedException e)
        {
            if (change.Upload is null) File.Delete(archive); // A retry fetches it again.
            throw new ModRefusedException($"{change.Name}: {e.Message}");
        }
    }

    private async Task<ModSwap> BackUpAsync(bool clientOnly, ServerPause spt, CancellationToken ct)
    {
        _step = "Backing up";
        try
        {
            var backup = clientOnly ? backups.CreateClientCopy(ct) : backups.Create(ct);
            ct.ThrowIfCancellationRequested();
            var swap = Swap(new PendingChange(backup, clientOnly));
            swap.Begin();
            return swap;
        }
        catch (Exception e) when (!ct.IsCancellationRequested)
        {
            await StartAfterFailureAsync(spt, ct);
            // SPT's mods can make files that the manager may not read. The container's start repairs that.
            var repair = e is UnauthorizedAccessException ? " With Docker, restarting the container repairs the rights." : "";
            throw new ChangeFailedException($"The backup could not be made: {Sentence(e.Message)}{repair}", e);
        }
    }

    private async Task UndoAsync(ModSwap swap, bool clientOnly, ServerPause spt, Outcome mods, CancellationToken ct)
    {
        _step = Undoing;
        try
        {
            if (!clientOnly && !await spt.StopAsync(CancellationToken.None)) throw new IOException("SPT did not stop.");
            swap.Undo();
        }
        catch (Exception e)
        {
            mods.Text = NotRestored(e, swap.Backup);
            return;
        }
        mods.Text = AfterUndo(swap);
        await StartAfterFailureAsync(spt, ct);
    }

    // How it went is told by SPT's state. Not started when the manager is closing.
    private async Task StartAfterFailureAsync(ServerPause spt, CancellationToken ct)
    {
        if (spt.WasRunning) _step = Starting;
        try
        {
            await spt.StartAgainAsync(ct);
        }
        catch (OperationCanceledException)
        {
        }
    }

    private static string NotRestored(Exception e, string backup) =>
        $"The previous mods could not be put back: {Sentence(e.Message)} The backup is in {backup}. Restart the manager to try again.";

    /// <summary>The files are back. Does what is left, and returns what to say about the mods.</summary>
    private string AfterUndo(ModSwap swap)
    {
        var text = Restored;
        if (Trouble(swap.Finish) is { } trouble) text += $" {trouble} The next start puts them back once more.";
        if (PackTrouble() is { } packTrouble) text += $" {packTrouble}";
        return text;
    }

    // The mods are right whether or not this works, so it is only reported.
    private string? PackTrouble() => Trouble(() => changed.ModsChanged(store.Load())) is { } trouble
        ? $"The files for players could not be updated: {trouble}"
        : null;

    private static string? Trouble(Action action)
    {
        try
        {
            action();
            return null;
        }
        catch (Exception e)
        {
            return Sentence(e.Message);
        }
    }

    private ModSwap Swap(PendingChange pending) => new(pending, _journal, backups, files, store);

    private void Enter()
    {
        if (Interlocked.CompareExchange(ref _busy, 1, 0) != 0)
            throw new InvalidOperationException("Another change is running.");
    }

    private void Leave()
    {
        _step = null;
        Volatile.Write(ref _busy, 0);
    }

    /// <summary>Every message is put together here: what went wrong, then the mods, then SPT.</summary>
    private static string Describe(string what, string mods, string spt) => $"{Sentence(what)} {mods} {spt}";

    private static string Sentence(string text) => text.TrimEnd() is var trimmed && trimmed.EndsWith('.') ? trimmed : trimmed + ".";

    /// <summary>What has happened to the mods so far.</summary>
    private sealed class Outcome
    {
        public required string Text { get; set; }
    }
}
