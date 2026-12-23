using Manager.Core.Mods;

namespace Manager.Web;

/// <summary>
/// Plans waiting for the user's yes. A plan only fits the mods it was made for, so all are dropped when the mods change.
/// An upload is deleted with its plan, and only the newest one waits, because they can be large.
/// </summary>
internal sealed class PlanStore(TimeProvider time, UploadFolder uploads)
{
    private const int Most = 20;
    private static readonly TimeSpan Life = TimeSpan.FromMinutes(10);

    private readonly Lock _lock = new();
    private readonly List<(ChangePlan Plan, DateTimeOffset Until)> _plans = []; // Oldest first.
    private int _generation;

    /// <summary>Changes whenever plans are dropped. Read it before making a plan.</summary>
    public int Generation
    {
        get { lock (_lock) return _generation; }
    }

    /// <summary>False if the mods have changed since <paramref name="generation"/> was read.</summary>
    public bool Add(ChangePlan plan, int generation)
    {
        lock (_lock)
        {
            if (generation != _generation) return false;
            Drop(p => p.Until <= time.GetUtcNow());
            if (HasUpload(plan)) Drop(p => HasUpload(p.Plan));
            if (_plans.Count == Most) Drop(p => p == _plans[0]);
            _plans.Add((plan, time.GetUtcNow() + Life));
            return true;
        }
    }

    /// <summary>Hands out a plan once, or null. Its upload is then the caller's to delete.</summary>
    public ChangePlan? Take(Guid id)
    {
        lock (_lock)
        {
            Drop(p => p.Until <= time.GetUtcNow());
            var index = _plans.FindIndex(p => p.Plan.Id == id);
            if (index < 0) return null;
            var plan = _plans[index].Plan;
            _plans.RemoveAt(index);
            return plan;
        }
    }

    public void DropAll()
    {
        lock (_lock)
        {
            _generation++;
            Drop(_ => true);
        }
    }

    private void Drop(Func<(ChangePlan Plan, DateTimeOffset Until), bool> unwanted)
    {
        foreach (var entry in _plans.Where(unwanted).ToList())
        {
            _plans.Remove(entry);
            uploads.Delete(entry.Plan);
        }
    }

    private static bool HasUpload(ChangePlan plan) => plan.Changes.Any(c => c.Upload is not null);
}
