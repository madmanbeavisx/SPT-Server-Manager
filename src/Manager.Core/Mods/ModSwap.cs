using Manager.Core.Archives;

namespace Manager.Core.Mods;

/// <summary>A change that is ready to be made: its archive is downloaded and checked.</summary>
internal sealed record PreparedChange(ModChange Change, string? Archive, InstalledMod? Previous, bool ClientOnly);

/// <summary>
/// Swaps the mod files, and can put the previous ones back (Command). change.json exists from
/// <see cref="Begin"/> until <see cref="Finish"/>, which comes after <see cref="Execute"/> or <see cref="Undo"/>.
/// </summary>
internal sealed class ModSwap(
    PendingChange pending, ChangeJournal journal, BackupService backups, IModFiles files, IModStore store)
{
    public string Backup => pending.Backup;

    public void Begin() => journal.Write(pending);

    public void Execute(IReadOnlyList<PreparedChange> changes, Action<string> report, CancellationToken ct)
    {
        foreach (var change in changes)
        {
            ct.ThrowIfCancellationRequested();
            var what = $"{Verb(change.Change.Kind)} {change.Change.Name}";
            report(what);
            try
            {
                Apply(change);
            }
            catch (Exception e)
            {
                // Damage inside an archive only shows when it is unpacked, so a retry fetches it again.
                if (e is ModRefusedException && change is { Archive: not null, Change.Upload: null }) File.Delete(change.Archive);
                throw new ChangeFailedException($"{what} failed: {e.Message}", e);
            }
        }
    }

    public void Undo() => backups.Restore(pending.Backup, pending.ClientOnly);

    public void Finish()
    {
        journal.Clear();
        if (!pending.ClientOnly) return;
        try
        {
            backups.DeleteClientCopy();
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // The next change of client files replaces it.
        }
    }

    // The list is saved after every mod, because removing one reads it.
    private void Apply(PreparedChange prepared)
    {
        var installed = store.Load();
        var change = prepared.Change;
        var others = installed.Where(m => m.ModId != change.ModId);
        if (prepared.Archive is null)
        {
            files.Remove(prepared.Previous!);
            store.Save(others.ToList());
            return;
        }

        var details = new InstalledMod(change.ModId, change.Guid, change.Name, change.Version!.Version, change.Version.Id,
            FikaMods.Contains(change.ModId), change.DependsOn, [], [], change.Source,
            OwnFile: change is { Upload: not null, Source: null } && !UploadedMods.Contains(change.ModId));
        var mod = files.Install(details, prepared.Archive, installed);
        store.Save(others.Append(mod).ToList());
    }

    private static string Verb(ChangeKind kind) => kind switch
    {
        ChangeKind.Install => "Installing",
        ChangeKind.Update => "Updating",
        _ => "Removing",
    };
}
