using Manager.Core.Mods;
using Manager.Core.Server;

namespace Manager.Web;

/// <summary>What is done once before SPT is started for the first time: repairs, Fika, and a backup for a new SPT.</summary>
internal sealed class StartupWork(
    OperationGate gate, ChangeRunner runner, StartGuard guard, ChangeReport report, IModStore store, IModsChanged changed,
    IFikaSetup fika, IServerProcess server, DownloadFolder downloads, SptTrial trial, SptUpdates update)
{
    /// <summary>Returns when it is done. <paramref name="check"/> may refuse it.</summary>
    public Task Begin(Action check)
    {
        var operation = Operation.Startup();
        operation.Step = "Checking the mods";
        return gate.Begin(operation, check, closing => RunAsync(operation, closing));
    }

    private async Task RunAsync(Operation operation, CancellationToken ct)
    {
        IReadOnlyList<InstalledMod> mods = [];
        var recovered = await report.RunAsync(() =>
        {
            runner.RecoverInterrupted();
            mods = store.Load();
            return Task.CompletedTask;
        });
        if (!recovered) return;
        // Says so if the previous mods or the previous SPT were put back.
        string?[] news = [update.TakeMessage(), runner.LastError];
        var recovery = gate.LastError = report.Clean(news.Any(n => n is not null) ? string.Join(' ', news.OfType<string>()) : null);
        if (guard.UndoIsUnfinished) return;
        downloads.Clear(mods);

        // Without these SPT still works.
        operation.Step = "Getting the files for players ready";
        await report.RunAsync(() =>
        {
            changed.ModsChanged(mods);
            return Task.CompletedTask;
        }, before: (recovery is null ? "" : recovery + " ") + "The files for players could not be updated: ");

        await report.RunAsync(async () =>
        {
            var hasFika = fika.InstalledVersion() is not null;
            if (trial.IsOpen && (hasFika || update.IsTrying))
            {
                operation.Step = "Backing up before the first start of the new SPT";
                await Task.Run(() => trial.BackUp(ct), ct);
            }
            ct.ThrowIfCancellationRequested();
            if (!hasFika)
            {
                operation.Step = "Getting ready to install Fika";
                await fika.InstallAndStartAsync(ct);
                gate.LastError = recovery; // Installing made them again.
                return;
            }
            if (fika.IsBehind)
            {
                operation.Step = "Getting ready to update Fika";
                await fika.MatchAndStartAsync(ct);
                gate.LastError = recovery;
                return;
            }
            operation.Step = "Starting SPT";
            await server.StartAsync(ct);
        });

        if (trial.IsOpen) operation.Step = "Checking that the new SPT runs";
        var trouble = await trial.EndAsync(ct);
        if (trouble is not null || !trial.IsOpen) update.End(trouble); // Still open when the manager closes: tried again next time.
        if (trouble is not null) gate.LastError = gate.LastError is { } known ? $"{trouble} {known}" : trouble;
    }
}
