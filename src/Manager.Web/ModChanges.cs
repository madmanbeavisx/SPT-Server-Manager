using Manager.Core.Mods;

namespace Manager.Web;

/// <summary>Plans mod changes and makes them in the background.</summary>
internal interface IModChanges
{
    Task<ChangePlan> PlanAsync(ChangeKind kind, IReadOnlyList<int> modIds, CancellationToken ct);

    /// <summary>Receives an archive and plans its install. The name is the file's name on the user's computer.</summary>
    Task<ChangePlan> PlanUploadAsync(string? name, Stream upload, CancellationToken ct);

    /// <summary>Begins the change and returns. How it went is in the status.</summary>
    void Apply(Guid planId);

    /// <summary>Begins the first install of Fika again, and starts SPT after it.</summary>
    void RetryFika();
}

internal sealed class ModChanges(
    OperationGate gate, ModPlanner planner, PlanStore plans, ChangeRunner runner, IFikaSetup fika,
    StartGuard guard, ChangeReport report, TimeProvider time, UploadFolder uploads, UploadPlanner uploadPlanner,
    IHostApplicationLifetime lifetime) : IModChanges
{
    // Planning asks the Forge several times, and each may have to wait.
    private static readonly TimeSpan PlanLimit = TimeSpan.FromSeconds(60);

    private readonly SemaphoreSlim _upload = new(1, 1);

    public async Task<ChangePlan> PlanAsync(ChangeKind kind, IReadOnlyList<int> modIds, CancellationToken ct)
    {
        var generation = plans.Generation; // First, so that a change that begins right after the checks is noticed.
        RefuseWhileChanging();

        var plan = await ForgeLimit.RunAsync(PlanLimit, time, ct, limited => kind switch
        {
            ChangeKind.Install => planner.InstallAsync(modIds.Single(), limited),
            ChangeKind.Update => planner.UpdateAsync(modIds, limited),
            _ => planner.RemoveAsync(modIds.Single(), limited),
        });
        return Keep(plan, generation);
    }

    public async Task<ChangePlan> PlanUploadAsync(string? name, Stream upload, CancellationToken ct)
    {
        if (!_upload.Wait(0, CancellationToken.None)) throw RefusedException.Conflict("Another upload is running. Try again when that is done.");
        try
        {
            RefuseWhileChanging();
            var file = await ReceiveAsync(upload, ct);
            try
            {
                var generation = plans.Generation; // After the upload, which can take long.
                RefuseWhileChanging();
                return Keep(await Task.Run(() => uploadPlanner.Plan(file, name), ct), generation);
            }
            catch
            {
                uploads.Delete(file);
                throw;
            }
        }
        finally
        {
            _upload.Release();
        }
    }

    public void Apply(Guid planId)
    {
        ChangePlan? plan = null;
        Begin(
            () => plan = plans.Take(planId)
                ?? throw new RefusedException(StatusCodes.Status404NotFound, "This is too old to confirm. Choose the change again."),
            async ct =>
            {
                try
                {
                    await runner.ApplyAsync(plan!, ct);
                }
                finally
                {
                    uploads.Delete(plan!);
                }
            });
    }

    public void RetryFika() => Begin(
        () =>
        {
            if (fika.InstalledVersion() is not null) throw RefusedException.Conflict("Fika is already installed.");
        },
        fika.InstallAndStartAsync);

    // Ends when the manager closes, so that a long upload does not hold that up.
    private async Task<string> ReceiveAsync(Stream upload, CancellationToken ct)
    {
        using var either = CancellationTokenSource.CreateLinkedTokenSource(ct, lifetime.ApplicationStopping);
        try
        {
            return await uploads.SaveAsync(upload, either.Token);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw RefusedException.Conflict("The manager is closing.");
        }
    }

    private void RefuseWhileChanging()
    {
        if (gate.Current is { IsChange: true } other) throw RefusedException.Conflict(other.Refusal);
        guard.RefuseWhileUndoIsUnfinished();
    }

    private ChangePlan Keep(ChangePlan plan, int generation) =>
        plans.Add(plan, generation) ? plan
            : throw RefusedException.Conflict("The mods were changed in the meantime. Try again.");

    private void Begin(Action check, Func<CancellationToken, Task> change)
    {
        var operation = Operation.Change();
        operation.Step = "Getting ready";
        _ = gate.Begin(
            operation,
            () =>
            {
                guard.RefuseWhileUndoIsUnfinished();
                check();
                plans.DropAll();
                gate.LastError = null;
            },
            ct => report.RunAsync(() => change(ct)));
    }
}
