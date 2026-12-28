using Manager.Core.Mods;
using Manager.Core.Server;

namespace Manager.Web;

/// <summary>
/// Gets everything going when the manager starts, and stops SPT when it closes. The start runs in the background, so
/// the page works meanwhile. The closing is done before the web server closes, which may have to wait for a download.
/// </summary>
internal sealed class StartupService(
    OperationGate gate, ChangeRunner runner, StartGuard guard, ChangeReport report, IModStore store, IModsChanged changed,
    IFikaSetup fika, IServerProcess server, DownloadFolder downloads, UploadFolder uploads, SptTrial trial) : IHostedLifecycleService
{
    private readonly Lock _lock = new();
    private Task? _closing;

    /// <summary>Before the web server listens, so that no request can come first.</summary>
    public Task StartingAsync(CancellationToken ct)
    {
        uploads.Clear();
        trial.Begin();
        var operation = Operation.Startup();
        operation.Step = "Checking the mods";
        _ = gate.Begin(operation, () => { }, closing => RunAsync(operation, closing));
        return Task.CompletedTask;
    }

    /// <summary>The host may call this more than once.</summary>
    public Task StoppingAsync(CancellationToken ct)
    {
        lock (_lock) return _closing ??= Task.Run(() => CloseAsync(ct), CancellationToken.None);
    }

    private async Task CloseAsync(CancellationToken ct)
    {
        await gate.CloseAsync(ct);
        await server.StopAsync(CancellationToken.None);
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
        var recovery = gate.LastError = report.Clean(runner.LastError); // Says so if the previous mods were put back.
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
            if (fika.InstalledVersion() is null)
            {
                operation.Step = "Getting ready to install Fika";
                await fika.InstallAndStartAsync(ct);
                gate.LastError = recovery; // Installing made them again.
                return;
            }
            if (trial.IsOpen)
            {
                operation.Step = "Backing up before the first start of the new SPT";
                await Task.Run(() => trial.BackUp(ct), ct);
            }
            ct.ThrowIfCancellationRequested();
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
        if (await trial.EndAsync(ct) is { } trouble) gate.LastError = gate.LastError is { } known ? $"{trouble} {known}" : trouble;
    }

    public Task StartAsync(CancellationToken ct) => Task.CompletedTask;
    public Task StartedAsync(CancellationToken ct) => Task.CompletedTask;
    public Task StopAsync(CancellationToken ct) => Task.CompletedTask;
    public Task StoppedAsync(CancellationToken ct) => Task.CompletedTask;
}
