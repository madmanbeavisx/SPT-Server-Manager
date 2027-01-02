using Manager.Core.Archives;
using Manager.Core.Forge;

namespace Manager.Core.Mods;

/// <summary>A mod the user asked for, at the version it will get.</summary>
internal sealed record PlanTarget(int ModId, string Guid, string Name, ForgeVersion Version);

/// <summary>
/// Builds one plan from the mods asked for and everything they need (Builder). What a mod needs comes before it.
/// Use an instance once.
/// </summary>
/// <param name="repairs">Mods that stay as they are, but get what they need.</param>
/// <param name="removed">Mods that are removed in the same plan. They are not in <paramref name="installed"/>.</param>
internal sealed class PlanBuilder(
    IForgeClient forge, string sptVersion, IReadOnlyList<InstalledMod> installed, IReadOnlyList<PlanTarget> targets,
    IReadOnlyList<InstalledMod>? repairs = null, IReadOnlyList<InstalledMod>? removed = null)
{
    private readonly Dictionary<int, InstalledMod> _installed = installed.ToDictionary(m => m.ModId);
    private readonly Dictionary<int, PlanTarget> _targets = targets.ToDictionary(t => t.ModId);
    private readonly HashSet<int> _visited = [];
    // Versions picked for dependencies. Also ends the walk when mods need each other.
    private readonly Dictionary<int, string> _picked = [];
    private readonly Dictionary<int, List<string>> _neededBy = [];
    private readonly List<ModChange> _changes = [];
    private readonly List<string> _warnings = [];

    /// <summary>The mod asked for that made <see cref="BuildAsync"/> refuse.</summary>
    public ModName? Refused { get; private set; }

    public async Task<ChangePlan> BuildAsync(CancellationToken ct)
    {
        foreach (var target in targets) await AddTargetAsync(target, ct);
        foreach (var mod in repairs ?? []) await RepairAsync(mod, ct);
        var changes = _changes.Select(c => c with { NeededBy = _neededBy.GetValueOrDefault(c.ModId) }).ToList();
        return new ChangePlan(Guid.NewGuid(), changes, _warnings.Distinct().ToList());
    }

    private async Task RepairAsync(InstalledMod mod, CancellationToken ct)
    {
        try
        {
            foreach (var need in await forge.GetDependenciesAsync(mod.ModId, mod.Version, sptVersion, ct))
                await AddNeededAsync(need, mod.ModId, mod.Name, ct);
        }
        catch (ModRefusedException)
        {
            Refused ??= new ModName(mod.ModId, mod.Name);
            throw;
        }
    }

    private async Task AddTargetAsync(PlanTarget target, CancellationToken ct)
    {
        if (!_visited.Add(target.ModId)) return;
        try
        {
            var needs = await forge.GetDependenciesAsync(target.ModId, target.Version.Version, sptVersion, ct);
            foreach (var need in needs) await AddNeededAsync(need, target.ModId, target.Name, ct);
            AddChange(target, needs);
        }
        catch (ModRefusedException)
        {
            Refused ??= new ModName(target.ModId, target.Name);
            throw;
        }
    }

    private async Task AddNeededAsync(ForgeDependency need, int parentId, string parent, CancellationToken ct)
    {
        // Fika's own two mods are planned as a pair.
        if (FikaMods.Contains(need.ModId) && FikaMods.Contains(parentId)) return;

        if (removed?.Any(m => m.ModId == need.ModId) == true)
            throw new ModRefusedException($"{parent} needs {need.Name}, which is being removed.");
        if (need.Conflict)
            throw new ModRefusedException($"{parent} needs {need.Name}, but no version of it suits every mod that needs it.");
        if (need.Version is not { } pick)
            throw new ModRefusedException($"{parent} needs {need.Name}, which has no version for SPT {sptVersion}.");

        if (FikaMods.Contains(need.ModId))
        {
            CheckFika(need.Name, pick, need.ModId, parent);
            return;
        }

        if ((_targets.GetValueOrDefault(need.ModId)?.Version.Version ?? _picked.GetValueOrDefault(need.ModId)) is { } planned)
        {
            if (Compare(planned, pick.Version) != 0)
                throw new ModRefusedException(
                    $"{parent} needs {need.Name} {pick.Version}, but this change would have {planned}.");
            if (_targets.TryGetValue(need.ModId, out var target)) await AddTargetAsync(target, ct);
            else if (!_neededBy[need.ModId].Contains(parent)) _neededBy[need.ModId].Add(parent);
            return;
        }

        var present = _installed.GetValueOrDefault(need.ModId);
        if (present is not null && !UploadedMods.IsFromForge(present))
        {
            if (Compare(present.Version, pick.Version) != 0)
                _warnings.Add($"{parent} asks for {need.Name} {pick.Version}, but {present.Version} is installed and not from the Forge. It is left as it is.");
            return;
        }
        var order = present is null ? -1 : Compare(present.Version, pick.Version);
        if (order > 0)
        {
            _warnings.Add($"{need.Name} {present!.Version} is newer than the {pick.Version} picked for {parent}. It is left as it is.");
            return;
        }

        _picked.Add(need.ModId, pick.Version);
        _neededBy.Add(need.ModId, [parent]);
        foreach (var child in need.Children) await AddNeededAsync(child, need.ModId, need.Name, ct);
        if (order == 0) return;

        if (present is not null)
            _warnings.Add($"{need.Name} is also updated, from {present.Version} to {pick.Version}, because {parent} needs it.");
        // The Forge's dependency list has no GUIDs.
        var guid = present?.Guid ?? (await forge.GetModAsync(need.ModId, sptVersion, pick.Version, ct)).Guid;
        AddChange(new PlanTarget(need.ModId, guid, need.Name, pick), need.Children);
    }

    private void CheckFika(string name, ForgeVersion pick, int modId, string parent)
    {
        var version = _targets.GetValueOrDefault(modId)?.Version.Version ?? _installed.GetValueOrDefault(modId)?.Version
            ?? throw new ModRefusedException($"{parent} needs {name}, which is not installed. Install Fika first.");
        if (Compare(version, pick.Version) != 0)
            _warnings.Add($"{parent} asks for {name} {pick.Version}, but {version} is used. Fika is not changed for it.");
    }

    private void AddChange(PlanTarget mod, IReadOnlyList<ForgeDependency> needs)
    {
        var kind = _installed.ContainsKey(mod.ModId) ? ChangeKind.Update : ChangeKind.Install;
        var dependsOn = needs.Select(n => n.ModId).Where(id => id != mod.ModId).Distinct().ToList();
        _changes.Add(new ModChange(kind, mod.ModId, mod.Guid, mod.Name, mod.Version, dependsOn));

        if (FikaMods.Contains(mod.ModId)) return;
        if (mod.Version.FikaCompatibility == "incompatible")
            _warnings.Add($"{mod.Name} does not work with Fika.");
        else if (mod.Version.FikaCompatibility != "compatible")
            _warnings.Add($"{mod.Name} may not work with Fika: the Forge does not say.");
    }

    private static int Compare(string a, string b) => ModVersionOrder.Instance.Compare(a, b);
}
