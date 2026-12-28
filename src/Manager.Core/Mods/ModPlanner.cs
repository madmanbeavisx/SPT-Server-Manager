using Manager.Core.Archives;
using Manager.Core.Forge;

namespace Manager.Core.Mods;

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
        var fika = modIds.Any(FikaMods.Contains);
        if (fika && fikaPin is not null)
        {
            fika = false;
            leftOut.Add($"Fika is held at {fikaPin} by FIKA_VERSION in compose.yaml.");
        }
        var wanted = modIds.Where(id => !FikaMods.Contains(id)).Distinct().Select(id => Find(installed, id)).ToList();
        if (fika) wanted.InsertRange(0, FikaPair(installed));
        if (wanted.Count == 0) throw new ModRefusedException(leftOut.FirstOrDefault() ?? "There is nothing to update.");

        var report = await forge.GetUpdatesAsync(UploadedMods.ForgeVersions(installed), sptVersion, ct);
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

        // One refused mod must not hold up the others, so the plan is made again without it.
        while (targets.Count > 0)
        {
            var builder = Builder(installed, targets);
            try
            {
                var plan = await builder.BuildAsync(ct);
                return plan with { Warnings = [.. leftOut, .. plan.Warnings] };
            }
            catch (ModRefusedException e) when (builder.Refused is { } refused)
            {
                leftOut.Add($"{refused.Name} is not updated: {e.Message}");
                targets.RemoveAll(t => t.ModId == refused.ModId
                    || (FikaMods.Contains(t.ModId) && FikaMods.Contains(refused.ModId)));
            }
        }
        throw new ModRefusedException(string.Join(' ', leftOut));
    }

    // Needs nothing from the Forge, but a refusal must still arrive through the task.
    public async Task<ChangePlan> RemoveAsync(int modId, CancellationToken ct) => await Task.FromResult(PlanRemoval(modId));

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

    private ChangePlan PlanRemoval(int modId)
    {
        if (FikaMods.Contains(modId)) throw new ModRefusedException("Fika cannot be removed.");
        var installed = store.Load();
        var mod = Find(installed, modId);
        var needing = installed.Where(m => m.ModId != modId && m.DependsOn.Contains(modId)).Select(m => m.Name).ToList();
        if (needing.Count > 0)
            throw new ModRefusedException($"{mod.Name} is needed by {string.Join(", ", needing)}.");

        return new ChangePlan(Guid.NewGuid(), [new ModChange(ChangeKind.Remove, modId, mod.Guid, mod.Name, null, [])], []);
    }

    private PlanBuilder Builder(IReadOnlyList<InstalledMod> installed, IReadOnlyList<PlanTarget> targets) =>
        new(forge, sptVersion, installed, targets);

    private static InstalledMod Find(IReadOnlyList<InstalledMod> installed, int modId) =>
        installed.FirstOrDefault(m => m.ModId == modId) ?? throw new ModRefusedException($"Mod {modId} is not installed.");

    private static InstalledMod[] FikaPair(IReadOnlyList<InstalledMod> installed) =>
        [Find(installed, FikaMods.Server), Find(installed, FikaMods.Client)];

    private string WhyNot(InstalledMod mod, UpdateReport report) =>
        UploadedMods.Contains(mod.ModId) ? $"{mod.Name} is not on the Forge. Upload its new version."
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
