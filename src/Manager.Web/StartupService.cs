using Manager.Core.Mods;
using Manager.Core.Server;

namespace Manager.Web;

/// <summary>
/// Gets everything going when the manager starts, and stops SPT when it closes. The start runs in the background, so
/// the page works meanwhile. The closing is done before the web server closes, which may have to wait for a download.
/// </summary>
internal sealed class StartupService(
    OperationGate gate, IServerProcess server, StartGuard guard, UploadFolder uploads, ModQueue queue, SptTrial trial, StartupWork work) : IHostedLifecycleService
{
    private readonly Lock _lock = new();
    private Task? _closing;

    /// <summary>Before the web server listens, so that no request can come first.</summary>
    public Task StartingAsync(CancellationToken ct)
    {
        uploads.Clear();
        queue.Open();
        trial.Begin();
        // An SPT that still runs uses the mods and profiles, so nothing else is done until the user has stopped it.
        if (guard.Leftover = server.TakeOverLeftover()) gate.LastError = StartGuard.LeftoverText;
        else _ = work.Begin(() => { });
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

    public Task StartAsync(CancellationToken ct) => Task.CompletedTask;
    public Task StartedAsync(CancellationToken ct) => Task.CompletedTask;
    public Task StopAsync(CancellationToken ct) => Task.CompletedTask;
    public Task StoppedAsync(CancellationToken ct) => Task.CompletedTask;
}
