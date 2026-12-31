using Manager.Core.Archives;
using Manager.Core.Forge;
using Manager.Core.GitHub;
using Manager.Core.Mods;

namespace Manager.Web;

/// <summary>A file of a release that the user can choose.</summary>
internal sealed record GitHubChoice(GitHubFile File, GitHubSource Source);

/// <summary>Either a plan, or the files to choose one from.</summary>
internal sealed record GitHubAnswer(ChangePlan? Plan, IReadOnlyList<GitHubChoice> Choices);

/// <summary>Plans mod changes and makes them in the background.</summary>
internal interface IModChanges
{
    Task<ChangePlan> PlanAsync(ChangeKind kind, IReadOnlyList<int> modIds, CancellationToken ct);

    /// <summary>Receives an archive and plans its install. The name is the file's name on the user's computer.</summary>
    Task<ChangePlan> PlanUploadAsync(string? name, Stream upload, CancellationToken ct);

    /// <summary>Downloads the mod that a link to GitHub means and plans its install, unless there are several to choose from.</summary>
    Task<GitHubAnswer> PlanGitHubAsync(string? link, CancellationToken ct);

    /// <summary>Begins the change and returns. How it went is in the status.</summary>
    void Apply(Guid planId);

    /// <summary>Begins the first install of Fika again, and starts SPT after it.</summary>
    void RetryFika();
}

internal sealed class ModChanges(
    OperationGate gate, ModPlanner planner, PlanStore plans, ChangeRunner runner, IFikaSetup fika,
    StartGuard guard, ChangeReport report, TimeProvider time, UploadFolder uploads, UploadPlanner uploadPlanner,
    IGitHub github, GitHubUpdates githubUpdates, IModStore store, IHostApplicationLifetime lifetime) : IModChanges
{
    // Planning asks the Forge several times, and each may have to wait.
    private static readonly TimeSpan PlanLimit = TimeSpan.FromSeconds(60);

    private readonly SemaphoreSlim _upload = new(1, 1);

    public async Task<ChangePlan> PlanAsync(ChangeKind kind, IReadOnlyList<int> modIds, CancellationToken ct)
    {
        var generation = plans.Generation; // First, so that a change that begins right after the checks is noticed.
        RefuseWhileChanging();

        var plan = kind == ChangeKind.Update ? await PlanUpdateAsync(modIds, ct)
            : await ForgeLimit.RunAsync(PlanLimit, time, ct, limited => kind == ChangeKind.Install
                ? planner.InstallAsync(modIds.Single(), limited)
                : planner.RemoveAsync(modIds.Single(), limited));
        return Keep(plan, generation);
    }

    // The Forge and GitHub each know their own mods. If one of them cannot help, the other's updates still go ahead.
    private async Task<ChangePlan> PlanUpdateAsync(IReadOnlyList<int> modIds, CancellationToken ct)
    {
        var fromGitHub = githubUpdates.Among(modIds);
        var others = modIds.Except(fromGitHub).ToList();
        Func<Task<ChangePlan>> askForge = () => ForgeLimit.RunAsync(PlanLimit, time, ct, limited => planner.UpdateAsync(others, limited));
        Func<Task<ChangePlan>> askGitHub = () => githubUpdates.PlanAsync(fromGitHub, ct);
        if (fromGitHub.Count == 0) return await askForge();
        if (others.Count == 0) return await askGitHub();

        var changes = new List<ModChange>();
        var warnings = new List<string>();
        foreach (var ask in new[] { askForge, askGitHub })
            try
            {
                var part = await ask();
                changes.AddRange(part.Changes);
                warnings.AddRange(part.Warnings);
            }
            catch (Exception e) when (e is ModRefusedException or ForgeUnavailableException or GitHubUnavailableException)
            {
                warnings.Add(e.Message);
            }
        return changes.Count > 0 ? new ChangePlan(Guid.NewGuid(), changes, warnings) : throw new ModRefusedException(string.Join(' ', warnings));
    }

    public Task<ChangePlan> PlanUploadAsync(string? name, Stream upload, CancellationToken ct) =>
        PlanFileAsync(limited => uploads.SaveAsync(upload, limited), name, null, ct);

    public async Task<GitHubAnswer> PlanGitHubAsync(string? link, CancellationToken ct)
    {
        var wanted = GitHubLink.Parse(link);
        RefuseWhileChanging();
        var release = await github.GetReleaseAsync(wanted.Owner, wanted.Repo, wanted.Tag, ct, askNow: true);
        var choices = release.Archives
            .Where(f => wanted.File is null || f.Name == wanted.File)
            .Select(f => new GitHubChoice(f, new GitHubSource(wanted.Owner, wanted.Repo, release.Tag, f.Name, release.Published)))
            .ToList();
        if (choices.Count == 0)
            throw new ModRefusedException(wanted.File is null
                ? $"Release {release.Tag} of {wanted.Owner}/{wanted.Repo} has no zip or 7z file."
                : $"Release {release.Tag} of {wanted.Owner}/{wanted.Repo} has no file {wanted.File}.");
        if (choices.Count > 1) return new GitHubAnswer(null, choices);

        var source = choices[0].Source;
        var name = release.Archives.Count == 1 ? source.Repo : UploadPlanner.NameWithoutVersion(source.File);
        return new GitHubAnswer(await PlanFileAsync(limited => github.DownloadAsync(source, limited), name, source, ct), []);
    }

    /// <param name="get">Gets the archive, and leaves nothing behind if that fails.</param>
    private async Task<ChangePlan> PlanFileAsync(
        Func<CancellationToken, Task<string>> get, string? name, GitHubSource? source, CancellationToken ct)
    {
        if (!_upload.Wait(0, CancellationToken.None))
            throw RefusedException.Conflict("Another upload or download is running. Try again when that is done.");
        try
        {
            RefuseWhileChanging();
            var file = await ReceiveAsync(get, ct);
            try
            {
                var generation = plans.Generation; // After the upload, which can take long.
                RefuseWhileChanging();
                return Keep(await Task.Run(() => uploadPlanner.Plan(file, name, source), ct), generation);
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
                    var leftOut = new List<(string Name, string Reason)>();
                    foreach (var change in plan!.Changes.Where(c => c is { Source: not null, Upload: null }).ToList())
                    {
                        gate.Current?.Step = $"Downloading {change.Name}";
                        try
                        {
                            var file = await DownloadAsync(change, change.Source!, ct);
                            plan = plan with { Changes = plan.Changes.Select(c => c == change ? c with { Upload = new UploadedArchive(file, []) } : c).ToList() };
                        }
                        catch (ModRefusedException e)
                        {
                            // One refused mod must not hold up the others.
                            plan = plan with { Changes = plan.Changes.Where(c => c != change).ToList() };
                            leftOut.Add((change.Name, e.Message));
                        }
                    }
                    if (plan.Changes.Count == 0)
                        throw new ChangeFailedException(string.Join(' ', leftOut.Select(m => $"Downloading {m.Name} failed: {m.Reason}")) + " No mods were changed.");
                    await runner.ApplyAsync(plan, ct);
                    if (leftOut.Count > 0)
                        throw new ChangeFailedException(string.Join(' ', leftOut.Select(m => $"{m.Name} was not updated: {m.Reason}")) + " The other mods were changed.");
                }
                finally
                {
                    uploads.Delete(plan!);
                }
            });
    }

    // Before anything is changed, while SPT still runs.
    private async Task<string> DownloadAsync(ModChange change, GitHubSource source, CancellationToken ct)
    {
        string? file = null;
        try
        {
            file = await github.DownloadAsync(source, ct);
            if (store.Load().FirstOrDefault(m => m.ModId == change.ModId) is { } mod) uploadPlanner.RefuseAnother(file, mod);
            return file;
        }
        catch (ModRefusedException e)
        {
            // The same file would be refused again, so it is not offered any more.
            if (file is not null)
            {
                githubUpdates.Refuse(change.ModId, source, e.Message);
                uploads.Delete(file);
            }
            throw;
        }
        catch (Exception e)
        {
            if (file is not null) uploads.Delete(file);
            if (e is OperationCanceledException && ct.IsCancellationRequested) throw;
            throw new ChangeFailedException($"Downloading {change.Name} failed: {e.Message.TrimEnd('.')}. No mods were changed.", e);
        }
    }

    public void RetryFika() => Begin(
        () =>
        {
            if (fika.InstalledVersion() is not null) throw RefusedException.Conflict("Fika is already installed.");
        },
        fika.InstallAndStartAsync);

    // Ends when the manager closes, so that a long upload does not hold that up.
    private async Task<string> ReceiveAsync(Func<CancellationToken, Task<string>> get, CancellationToken ct)
    {
        using var either = CancellationTokenSource.CreateLinkedTokenSource(ct, lifetime.ApplicationStopping);
        try
        {
            return await get(either.Token);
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
