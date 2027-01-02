using Manager.Core.Archives;
using Manager.Core.Forge;

namespace Manager.Core.Mods;

/// <summary>Mods of the Forge to change together, by their IDs. Removals can also be of other mods.</summary>
public sealed record ModBatch(
    IReadOnlyList<int> Installs, IReadOnlyList<int> Updates, IReadOnlyList<int> Repairs, IReadOnlyList<int> Removals);

/// <summary>What a batch involves. Included holds the mods asked for that were not left out. The warnings say why others were.</summary>
public sealed record BatchPlan(IReadOnlyList<ModChange> Changes, IReadOnlyList<string> Warnings, IReadOnlySet<int> Included);

/// <summary>
/// Works out what an install, update or removal involves, without changing anything. What cannot be done is
/// refused with a <see cref="ModRefusedException"/>.
/// </summary>
/// <param name="fikaPin">The version the user holds Fika at, or null.</param>
public class ModPlanner(IForgeClient forge, IModStore store, string sptVersion, string? fikaPin = null)
{
    public async Task<ChangePlan> InstallAsync(int modId, CancellationToken ct)
    {
        if (FikaMods.Contains(modId))
            throw new ModRefusedException("Fika is built in. Its two mods can only be changed together.");
        var installed = store.Load();
        if (installed.FirstOrDefault(m => m.ModId == modId) is { } present)
            throw new ModRefusedException($"{present.Name} is already installed.");

        var mod = await forge.GetModAsync(modId, sptVersion, null, ct);
        if (mod.Version is not { } version)
            throw new ModRefusedException($"{mod.Name} has no version for SPT {sptVersion}.");
        return await Builder(installed, [new PlanTarget(modId, mod.Guid, mod.Name, version)]).BuildAsync(ct);
    }

    /// <summary>Updates to the versions the Forge recommends. Mods that cannot be updated are left out with a warning.</summary>
    public async Task<ChangePlan> UpdateAsync(IReadOnlyList<int> modIds, CancellationToken ct)
    {
        var installed = store.Load();
        var leftOut = new List<string>();
        var targets = await UpdateTargetsAsync(installed, modIds, leftOut, ct);
        var plan = await TogetherAsync(installed, targets, [], [], leftOut, ct);
        return plan.Changes.Count > 0
            ? new ChangePlan(Guid.NewGuid(), plan.Changes, plan.Warnings)
            : throw new ModRefusedException(string.Join(' ', plan.Warnings));
    }

    /// <summary>Gets what an installed mod needs, and leaves the mod itself as it is.</summary>
    public async Task<ChangePlan> RepairAsync(int modId, CancellationToken ct)
    {
        var installed = store.Load();
        var mod = Find(installed, modId);
        if (!UploadedMods.IsFromForge(mod)) throw new ModRefusedException($"{mod.Name} is not on the Forge.");
        var plan = await new PlanBuilder(forge, sptVersion, installed, [], [mod]).BuildAsync(ct);
        return plan.Changes.Count > 0
            ? plan with { Repairs = new ModName(modId, mod.Name) }
            : throw new ModRefusedException($"{mod.Name} already has what it needs.");
    }

    /// <summary>
    /// Plans everything as one change. What cannot be done is left out with a warning, and so is what is not
    /// installed any more or is there already.
    /// </summary>
    public async Task<BatchPlan> BatchAsync(ModBatch batch, CancellationToken ct)
    {
        var installed = store.Load();
        var leftOut = new List<string>();
        var updates = batch.Updates.Where(id => installed.Any(m => m.ModId == id)).ToList();
        var targets = updates.Count > 0 ? await UpdateTargetsAsync(installed, updates, leftOut, ct) : [];
        foreach (var id in batch.Installs.Where(id => installed.All(m => m.ModId != id)))
        {
            var mod = await forge.GetModAsync(id, sptVersion, null, ct);
            if (mod.Version is { } version) targets.Add(new PlanTarget(id, mod.Guid, mod.Name, version));
            else leftOut.Add($"{mod.Name} is not installed: it has no version for SPT {sptVersion}.");
        }
        return await TogetherAsync(
            installed, targets, installed.Where(m => batch.Repairs.Contains(m.ModId)).ToList(),
            installed.Where(m => batch.Removals.Contains(m.ModId) && !FikaMods.Contains(m.ModId)).ToList(), leftOut, ct);
    }

    private async Task<List<PlanTarget>> UpdateTargetsAsync(
        IReadOnlyList<InstalledMod> installed, IReadOnlyList<int> modIds, List<string> leftOut, CancellationToken ct)
    {
        var fika = modIds.Any(FikaMods.Contains);
        if (fika && fikaPin is not null)
        {
            fika = false;
            leftOut.Add($"Fika is held at {fikaPin} by FIKA_VERSION in compose.yaml.");
        }
        var wanted = modIds.Where(id => !FikaMods.Contains(id)).Distinct().Select(id => Find(installed, id)).ToList();
        if (fika) wanted.InsertRange(0, FikaPair(installed));
        if (wanted.Count == 0)
        {
            if (leftOut.Count == 0) leftOut.Add("There is nothing to update.");
            return [];
        }

        // Fika's updates come from GitHub. If one of the two is away, the other's updates still go ahead.
        var report = UpdateReport.Empty;
        var fromForge = wanted.Where(UploadedMods.IsFromForge).ToList();
        if (fika)
        {
            try
            {
                report = await forge.GetUpdatesAsync(FikaPair(installed).ToDictionary(m => m.ModId, m => m.Version), sptVersion, ct);
            }
            catch (ForgeUnavailableException e) when (fromForge.Count > 0)
            {
                fika = false;
                wanted.RemoveAll(m => FikaMods.Contains(m.ModId));
                leftOut.Add($"Fika is not updated: {e.Message}");
            }
        }
        if (fromForge.Count > 0)
        {
            try
            {
                report = report.And(await forge.GetUpdatesAsync(UploadedMods.ForgeVersions(installed), sptVersion, ct));
            }
            catch (ForgeUnavailableException e) when (fika)
            {
                wanted.RemoveAll(fromForge.Contains);
                leftOut.AddRange(fromForge.Select(m => $"{m.Name} is not updated: {e.Message}"));
            }
        }
        var targets = new List<PlanTarget>();
        foreach (var mod in wanted)
        {
            if (report.Updates.TryGetValue(mod.ModId, out var version))
                targets.Add(new PlanTarget(mod.ModId, mod.Guid, mod.Name, version));
            else if (!FikaMods.Contains(mod.ModId))
                leftOut.Add(WhyNot(mod, report));
        }
        if (fika && WhyNotFika(installed, report) is { } reason)
        {
            targets.RemoveAll(t => FikaMods.Contains(t.ModId));
            leftOut.Add(reason);
        }
        return targets;
    }

    // One refused mod must not hold up the others, so the plan is made again without it.
    private async Task<BatchPlan> TogetherAsync(
        IReadOnlyList<InstalledMod> installed, IReadOnlyList<PlanTarget> wanted, IReadOnlyList<InstalledMod> repairs,
        IReadOnlyList<InstalledMod> removals, List<string> leftOut, CancellationToken ct)
    {
        while (true)
        {
            var staying = installed.Except(removals).ToList();
            var builder = new PlanBuilder(forge, sptVersion, staying, wanted, repairs, removals);
            ChangePlan plan;
            try
            {
                plan = await builder.BuildAsync(ct);
            }
            catch (ModRefusedException e) when (builder.Refused is { } refused)
            {
                var what = repairs.Any(m => m.ModId == refused.ModId) ? "does not get what it needs"
                    : installed.Any(m => m.ModId == refused.ModId) ? "is not updated" : "is not installed";
                leftOut.Add($"{refused.Name} {what}: {e.Message}");
                wanted = wanted.Where(t => t.ModId != refused.ModId
                    && !(FikaMods.Contains(t.ModId) && FikaMods.Contains(refused.ModId))).ToList();
                repairs = repairs.Where(m => m.ModId != refused.ModId).ToList();
                continue;
            }

            // What a mod needs can change with its update, so this is asked of the mods as they will be.
            var after = staying.Where(m => plan.Changes.All(c => c.ModId != m.ModId)).Select(m => (m.Name, m.DependsOn))
                .Concat(plan.Changes.Select(c => (c.Name, c.DependsOn))).ToList();
            var needed = removals
                .Select(mod => (Mod: mod, By: after.Where(m => m.DependsOn.Contains(mod.ModId)).Select(m => m.Name).ToList()))
                .Where(n => n.By.Count > 0).ToList();
            if (needed.Count == 0)
                return new BatchPlan(
                    [.. removals.Select(Removal), .. plan.Changes], [.. leftOut, .. plan.Warnings],
                    removals.Concat(repairs).Select(m => m.ModId).Concat(wanted.Select(t => t.ModId)).ToHashSet());

            leftOut.AddRange(needed.Select(n => $"{n.Mod.Name} is not removed: it is needed by {string.Join(", ", n.By)}."));
            removals = removals.Except(needed.Select(n => n.Mod)).ToList();
        }
    }

    /// <param name="alsoRemoved">Mods whose removal waits in the queue.</param>
    // Needs nothing from the Forge, but a refusal must still arrive through the task.
    public async Task<ChangePlan> RemoveAsync(int modId, CancellationToken ct, IReadOnlyList<int>? alsoRemoved = null) =>
        await Task.FromResult(PlanRemoval(modId, alsoRemoved ?? []));

    /// <summary>Puts both of Fika's mods at this version. Used when the manager starts.</summary>
    public async Task<ChangePlan> FikaAsync(string version, CancellationToken ct)
    {
        var installed = store.Load();
        PlanTarget[] both =
        [
            await PartAsync(FikaMods.Server, "server"),
            await PartAsync(FikaMods.Client, "client"),
        ];
        var targets = both.Where(t => installed.All(m => m.ModId != t.ModId || !ModVersionOrder.Same(m.Version, t.Version.Version))).ToList();
        if (targets.Count == 0) throw new ModRefusedException($"Fika {version} is already installed.");
        return await Builder(installed, targets).BuildAsync(ct);

        async Task<PlanTarget> PartAsync(int modId, string side)
        {
            var mod = await forge.GetModAsync(modId, sptVersion, version, ct);
            return mod.Version is { } found
                ? new PlanTarget(modId, mod.Guid, mod.Name, found)
                : throw new ModRefusedException($"Fika {version} has no {side} mod for SPT {sptVersion}.");
        }
    }

    private ChangePlan PlanRemoval(int modId, IReadOnlyList<int> alsoRemoved)
    {
        if (FikaMods.Contains(modId)) throw new ModRefusedException("Fika cannot be removed.");
        var installed = store.Load();
        var mod = Find(installed, modId);
        var needing = installed.Where(m => m.ModId != modId && m.DependsOn.Contains(modId)).ToList();
        var names = string.Join(", ", needing.Select(m => m.Name));
        if (needing.Any(m => !alsoRemoved.Contains(m.ModId)))
            throw new ModRefusedException($"{mod.Name} is needed by {names}. To remove them together, add that removal to the queue first.");

        return new ChangePlan(Guid.NewGuid(), [Removal(mod)], needing.Count == 0 ? []
            : [$"{mod.Name} is needed by {names}. That removal is in the queue, so this one has to go there too."])
        {
            QueueOnly = needing.Count > 0,
        };
    }

    private static ModChange Removal(InstalledMod mod) => new(ChangeKind.Remove, mod.ModId, mod.Guid, mod.Name, null, []);

    private PlanBuilder Builder(IReadOnlyList<InstalledMod> installed, IReadOnlyList<PlanTarget> targets) =>
        new(forge, sptVersion, installed, targets);

    private static InstalledMod Find(IReadOnlyList<InstalledMod> installed, int modId) =>
        installed.FirstOrDefault(m => m.ModId == modId) ?? throw new ModRefusedException($"Mod {modId} is not installed.");

    private static InstalledMod[] FikaPair(IReadOnlyList<InstalledMod> installed) =>
        [Find(installed, FikaMods.Server), Find(installed, FikaMods.Client)];

    private string WhyNot(InstalledMod mod, UpdateReport report) =>
        UploadedMods.IsOwnFile(mod) ? $"{mod.Name} is not on the Forge. Upload its new version."
        : report.Blocked.TryGetValue(mod.ModId, out var reason) ? $"{mod.Name} is not updated: {reason}"
        : report.Incompatible.Contains(mod.ModId) ? $"{mod.Name} is not updated: it has no version for SPT {sptVersion}."
        : $"{mod.Name} is already up to date.";

    // Null when Fika's two mods end up at one version.
    private string? WhyNotFika(IReadOnlyList<InstalledMod> installed, UpdateReport report)
    {
        var pair = FikaPair(installed);
        if (!pair.Any(m => report.Updates.ContainsKey(m.ModId)))
            return WhyNot(pair.FirstOrDefault(m => report.Blocked.ContainsKey(m.ModId)) ?? pair[0], report);

        var versions = pair.Select(m => report.Updates.GetValueOrDefault(m.ModId)?.Version ?? m.Version).ToList();
        return ModVersionOrder.Same(versions[0], versions[1])
            ? null
            : $"Fika is not updated: its server mod would be {versions[0]} and its client mod {versions[1]}.";
    }
}
