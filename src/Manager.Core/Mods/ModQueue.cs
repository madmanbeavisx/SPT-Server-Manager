using System.Text.Json;
using Manager.Core.Archives;

namespace Manager.Core.Mods;

/// <summary>
/// The changes that wait to be made together (Repository). It keeps what was asked for in queue.json, and uploaded
/// archives in a folder of its own. It can be used from any thread.
/// </summary>
public sealed class ModQueue(ManagerPaths paths, IModStore store, Action<string> log, long limit = ModQueue.MostBytes)
{
    public const long MostBytes = 5L * 1024 * 1024 * 1024;
    public const int Most = 200;
    private const string Unreadable = "queue-unreadable.json";

    private static readonly JsonSerializerOptions Json = new()
    {
        WriteIndented = true,
        RespectNullableAnnotations = true,
        RespectRequiredConstructorParameters = true,
    };

    private readonly Lock _lock = new();
    private long _revision = Environment.TickCount64; // So that it also differs after a restart.

    /// <summary>Changes with every change of the queue.</summary>
    public long Revision => Interlocked.Read(ref _revision);

    /// <summary>What was wrong with the saved queue, or null.</summary>
    public string? Trouble { get; private set; }

    /// <summary>Call once, before anything else. Never fails, because SPT works without the queue.</summary>
    public void Open()
    {
        lock (_lock)
            try
            {
                IReadOnlyList<QueueEntry> entries;
                try
                {
                    entries = Read();
                }
                catch (InvalidDataException)
                {
                    File.Move(paths.QueueJson, Path.Combine(paths.DataDir, Unreadable), overwrite: true);
                    Trouble = $"The saved queue could not be read, so it is empty now. The old file is {Unreadable}.";
                    log(Trouble);
                    return; // The archives stay until the next start.
                }
                if (!Directory.Exists(paths.Queue) || LinkSafeFiles.IsLink(paths.Queue)) return;
                var kept = entries.Select(e => e.Archive?.File).ToHashSet(StringComparer.Ordinal);
                foreach (var file in Directory.GetFiles(paths.Queue).Where(f => !kept.Contains(Path.GetFileName(f)))) Delete(file);
            }
            catch (Exception e)
            {
                Trouble = "The queue cannot be opened. See the manager's log.";
                log($"The queue cannot be opened: {e.Message}");
            }
    }

    /// <summary>The entries that still change something.</summary>
    public IReadOnlyList<QueueEntry> Pending()
    {
        lock (_lock)
        {
            var entries = Read();
            return entries.Count == 0 ? entries : Waiting(entries);
        }
    }

    /// <summary>Where the archive of an entry is, or null if it is gone.</summary>
    public string? FileOf(QueueEntry entry) =>
        entry.Archive is { } archive && PathOf(archive) is var file && File.Exists(file) ? file : null;

    /// <summary>Adds what a plan was asked for. An upload in the plan belongs to the queue from then on, also if this fails.</summary>
    public void Add(ChangePlan plan)
    {
        lock (_lock)
        {
            var moved = new List<string>();
            try
            {
                var added = EntriesOf(plan);
                var before = Read();
                var waiting = Waiting(before);
                // An update brings along what the mod needs, and must not be lost to this.
                if (plan.Repairs is { } mod && waiting.Any(e => e is { Repairs: false, Kind: ChangeKind.Update } && e.ModIds.Contains(mod.ModId)))
                    throw new ModRefusedException($"The update of {mod.Name} is in the queue already. It also gets what {mod.Name} needs.");
                var kept = waiting.Where(e => !added.Any(e.Meets)).ToList();
                if (kept.Count + added.Count > Most) throw new ModRefusedException($"The queue is full. It holds {Most} changes.");
                RefuseTooMuch(plan, kept);

                foreach (var upload in plan.Changes.Select(c => c.Upload).OfType<UploadedArchive>())
                {
                    Directory.CreateDirectory(paths.Queue);
                    var target = Path.Combine(paths.Queue, Path.GetFileName(upload.File));
                    File.Move(upload.File, target);
                    moved.Add(target);
                }
                Save(before, [.. kept, .. added]);
            }
            catch
            {
                foreach (var file in moved.Concat(plan.Changes.Select(c => c.Upload?.File).OfType<string>())) Delete(file);
                throw;
            }
        }
    }

    public void Remove(IReadOnlyCollection<Guid> ids)
    {
        lock (_lock)
        {
            var before = Read();
            Save(before, before.Where(e => !ids.Contains(e.Id)).ToList());
        }
    }

    /// <summary>Takes out what was just done, and what the mods' change has settled as well.</summary>
    public void Settle(IReadOnlyCollection<Guid> done)
    {
        lock (_lock)
        {
            var before = Read();
            var after = Waiting(before).Where(e => !done.Contains(e.Id)).ToList();
            if (after.Count < before.Count) Save(before, after);
        }
    }

    private List<QueueEntry> Waiting(IReadOnlyList<QueueEntry> entries)
    {
        var installed = store.Load();
        return entries.Where(e => !e.IsDone(installed)).ToList();
    }

    private void RefuseTooMuch(ChangePlan plan, IReadOnlyList<QueueEntry> kept)
    {
        var files = plan.Changes.Select(c => c.Upload?.File).OfType<string>().ToList();
        if (files.Count == 0) return;
        if (files.Concat(kept.Select(FileOf).OfType<string>()).Sum(file => new FileInfo(file).Length) > limit)
            throw new ModRefusedException("The files in the queue would be over 5 GB. Apply it or take something out first.");
    }

    private static List<QueueEntry> EntriesOf(ChangePlan plan)
    {
        if (plan.Repairs is { } mod)
            return [new QueueEntry(Guid.NewGuid(), ChangeKind.Install, [mod.ModId], mod.Name, null, plan.Changes.Select(Extra).ToList(), Repairs: true)];

        var entries = new List<QueueEntry>();
        var asked = plan.Changes.Where(c => c.NeededBy is null).ToList();
        // Fika's two mods only change together.
        if (asked.Where(c => FikaMods.Contains(c.ModId)).ToList() is { Count: > 0 } fika)
            entries.Add(new QueueEntry(Guid.NewGuid(), fika[0].Kind, [FikaMods.Server, FikaMods.Client], "Fika", fika[0].Version?.Version, ExtrasOf(plan, fika)));
        foreach (var change in asked.Where(c => !FikaMods.Contains(c.ModId)))
        {
            // The number of a new mod is only known when it is installed.
            IReadOnlyList<int> ids = change is { Upload: not null, Kind: ChangeKind.Install } ? [] : [change.ModId];
            var archive = change.Upload is { } upload ? new QueuedArchive(Path.GetFileName(upload.File), upload.Adds) : null;
            entries.Add(new QueueEntry(
                Guid.NewGuid(), change.Kind, ids, change.Name, change.Version?.Version, ExtrasOf(plan, [change]), archive, change.Source));
        }
        return entries;
    }

    // Also what the needed mods need themselves.
    private static List<QueuedExtra> ExtrasOf(ChangePlan plan, IReadOnlyList<ModChange> asked)
    {
        var found = new HashSet<int>();
        var open = new Queue<ModChange>(asked);
        while (open.TryDequeue(out var change))
            foreach (var extra in plan.Changes.Where(c => c.NeededBy is not null && change.DependsOn.Contains(c.ModId)))
                if (found.Add(extra.ModId)) open.Enqueue(extra);
        return plan.Changes.Where(c => found.Contains(c.ModId)).Select(Extra).ToList();
    }

    private static QueuedExtra Extra(ModChange change) =>
        new(change.ModId, change.Name, change.Version?.Version ?? "", change.NeededBy ?? []);

    private IReadOnlyList<QueueEntry> Read()
    {
        try
        {
            var entries = JsonSerializer.Deserialize<List<QueueEntry>>(File.ReadAllBytes(paths.QueueJson), Json);
            // The serializer does not reject null items in a list. A file name must not lead out of the folder.
            if (entries is null || entries.Any(e => e is null || e.Extras.Contains(null!)
                    || e.Archive is { } a && (a.File.Length == 0 || a.Adds.Contains(null!) || a.File.Any(c => !char.IsAsciiLetterOrDigit(c)))))
                throw new InvalidDataException("The queue (queue.json) cannot be read.");
            return entries;
        }
        catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException)
        {
            return [];
        }
        catch (JsonException e)
        {
            throw new InvalidDataException("The queue (queue.json) cannot be read.", e);
        }
    }

    private void Save(IReadOnlyList<QueueEntry> before, IReadOnlyList<QueueEntry> after)
    {
        Directory.CreateDirectory(paths.DataDir);
        var temp = paths.QueueJson + ".tmp";
        using (var stream = File.Create(temp))
        {
            JsonSerializer.Serialize(stream, after, Json);
            stream.Flush(flushToDisk: true);
        }
        File.Move(temp, paths.QueueJson, overwrite: true);
        Trouble = null;
        Interlocked.Increment(ref _revision);
        foreach (var gone in before.Where(e => e.Archive is not null && after.All(a => a.Id != e.Id))) Delete(PathOf(gone.Archive!));
    }

    private string PathOf(QueuedArchive archive) => Path.Combine(paths.Queue, archive.File);

    // What stays is cleared at the next start.
    private void Delete(string file)
    {
        try
        {
            File.Delete(file);
        }
        catch (Exception e)
        {
            log($"{file} could not be deleted: {e.Message}");
        }
    }
}
