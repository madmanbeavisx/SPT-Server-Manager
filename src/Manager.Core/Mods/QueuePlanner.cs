using Manager.Core.Archives;
using Manager.Core.Forge;
using Manager.Core.GitHub;

namespace Manager.Core.Mods;

/// <summary>Plans everything in the queue as one change. What cannot be done is left out with a warning and stays in the queue.</summary>
public sealed class QueuePlanner(ModQueue queue, ModPlanner planner, UploadPlanner uploads, GitHubUpdates gitHub, IModStore store)
{
    public async Task<ChangePlan> PlanAsync(CancellationToken ct)
    {
        var entries = queue.Pending();
        if (entries.Count == 0) throw new ModRefusedException("The queue is empty.");
        var installed = store.Load();
        var plan = new Parts();

        await AddForgeAsync(plan, entries.Where(e => e is { Archive: null, Source: null }).ToList(), ct);
        await AddGitHubUpdatesAsync(plan, entries.Where(e => e is { Archive: null, Source: not null }).ToList(), ct);
        AddArchives(plan, entries.Where(e => e.Archive is not null), installed);

        // An entry without changes of its own is not worth a plan.
        if (plan.Changes.Count == 0)
            throw new ModRefusedException(plan.Warnings.Count > 0 ? string.Join(' ', plan.Warnings) : "Nothing in the queue changes anything.");
        return new ChangePlan(Guid.NewGuid(), plan.Changes, plan.Warnings.Distinct().ToList()) { Entries = plan.Entries };
    }

    // Removals are planned here too, whatever the mods came from, because the Forge's mods may need them.
    private async Task AddForgeAsync(Parts plan, IReadOnlyList<QueueEntry> entries, CancellationToken ct)
    {
        if (entries.Count == 0) return;
        var removals = Ids(e => e.Kind == ChangeKind.Remove);
        var updates = Ids(e => e.Kind == ChangeKind.Update);
        var all = new ModBatch(Ids(e => e is { Kind: ChangeKind.Install, Repairs: false }), updates, Ids(e => e.Repairs), removals);
        var batch = await TryAsync(all, "What comes from the Forge stays in the queue.")
            // Fika comes from GitHub.
            ?? (updates.Any(FikaMods.Contains)
                ? await TryAsync(new ModBatch([], updates.Where(FikaMods.Contains).ToList(), [], removals), "Fika stays in the queue.") : null)
            ?? await planner.BatchAsync(new ModBatch([], [], [], removals), ct);
        plan.Changes.AddRange(batch.Changes);
        plan.Warnings.AddRange(batch.Warnings);
        plan.Entries.AddRange(entries.Where(e => e.ModIds.Any(batch.Included.Contains)).Select(e => e.Id));

        async Task<BatchPlan?> TryAsync(ModBatch part, string otherwise)
        {
            try
            {
                return await planner.BatchAsync(part, ct);
            }
            catch (ForgeUnavailableException e)
            {
                plan.Warnings.AddRange([e.Message, otherwise]);
                return null;
            }
        }

        List<int> Ids(Func<QueueEntry, bool> which) => entries.Where(which).SelectMany(e => e.ModIds).ToList();
    }

    private async Task AddGitHubUpdatesAsync(Parts plan, IReadOnlyList<QueueEntry> entries, CancellationToken ct)
    {
        if (entries.Count == 0) return;
        try
        {
            var part = await gitHub.PlanAsync(entries.SelectMany(e => e.ModIds).ToList(), ct);
            plan.Changes.AddRange(part.Changes);
            plan.Warnings.AddRange(part.Warnings);
            plan.Entries.AddRange(entries.Where(e => part.Changes.Any(c => e.ModIds.Contains(c.ModId))).Select(e => e.Id));
        }
        catch (Exception e) when (e is ModRefusedException or GitHubUnavailableException)
        {
            plan.Warnings.Add(e.Message);
        }
    }

    // Each is planned for the mods as the entries before it leave them.
    private void AddArchives(Parts plan, IEnumerable<QueueEntry> entries, IReadOnlyList<InstalledMod> installed)
    {
        var removed = installed.Where(m => plan.Changes.Any(c => c.Kind == ChangeKind.Remove && c.ModId == m.ModId)).ToList();
        var state = installed.Except(removed).ToList();
        foreach (var entry in entries)
        {
            if (queue.FileOf(entry) is not { } file)
            {
                plan.Warnings.Add($"The file of {entry.Name} is gone. Take it out of the queue and add it again.");
                continue;
            }
            try
            {
                var (part, result) = uploads.Plan(file, entry.Name, entry.Source, state, removed);
                if (plan.Changes.Any(c => c.ModId == result.ModId)) throw new ModRefusedException("Something else in the queue changes the same mod.");
                plan.Changes.AddRange(part.Changes);
                plan.Warnings.AddRange(part.Warnings);
                plan.Entries.Add(entry.Id);
                state = [.. state.Where(m => m.ModId != result.ModId), result];
            }
            catch (ModRefusedException e)
            {
                plan.Warnings.Add($"{entry.Name} is left out: {e.Message}");
            }
        }
    }

    private sealed class Parts
    {
        public List<ModChange> Changes { get; } = [];
        public List<string> Warnings { get; } = [];
        public List<Guid> Entries { get; } = [];
    }
}
