using Manager.Core.Archives;
using Manager.Core.Forge;

namespace Manager.Core.Mods;

/// <summary>A mod the user asked for, at the version it will get.</summary>
internal sealed record PlanTarget(int ModId, string Guid, string Name, ForgeVersion Version);

/// <summary>
/// Builds one plan from the mods asked for and everything they need (Builder). What a mod needs comes before it.
/// Use an instance once.
/// </summary>
internal sealed class PlanBuilder(
    IForgeClient forge, string sptVersion, IReadOnlyList<InstalledMod> installed, IReadOnlyList<PlanTarget> targets)
{
    private readonly Dictionary<int, InstalledMod> _installed = installed.ToDictionary(m => m.ModId);
    private readonly Dictionary<int, PlanTarget> _targets = targets.ToDictionary(t => t.ModId);
    private readonly HashSet<int> _visited = [];
    // Versions picked for dependencies. Also ends the walk when mods need each other.
    private readonly Dictionary<int, string> _picked = [];
    private readonly List<ModChange> _changes = [];
    private readonly List<string> _warnings = [];

    /// <summary>The mod asked for that made <see cref="BuildAsync"/> refuse.</summary>
    public PlanTarget? Refused { get; private set; }

    public async Task<ChangePlan> BuildAsync(CancellationToken ct)
    {
        foreach (var target in targets) await AddTargetAsync(target, ct);
        return new ChangePlan(Guid.NewGuid(), _changes, _warnings.Distinct().ToList());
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
            Refused ??= target;
            throw;
        }
    }

    private async Task AddNeededAsync(ForgeDependency need, int parentId, string parent, CancellationToken ct)
    {
        // Fika's own two mods are planned as a pair.
        if (FikaMods.Contains(need.ModId) && FikaMods.Contains(parentId)) return;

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
            return;
        }

        var present = _installed.GetValueOrDefault(need.ModId);
        var order = present is null ? -1 : Compare(present.Version, pick.Version);
        if (order > 0)
        {
            _warnings.Add($"{need.Name} {present!.Version} is newer than the {pick.Version} picked for {parent}. It is left as it is.");
            return;
        }

        _picked.Add(need.ModId, pick.Version);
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
