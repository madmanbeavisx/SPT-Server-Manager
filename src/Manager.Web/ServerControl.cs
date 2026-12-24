using Manager.Core.Mods;
using Manager.Core.Server;

namespace Manager.Web;

/// <summary>The three server buttons. Each returns when it is done.</summary>
internal interface IServerControl
{
    Task StartAsync();
    Task StopAsync();
    Task RestartAsync();
}

internal sealed class ServerControl(OperationGate gate, IServerProcess server, IFikaSetup fika, StartGuard guard) : IServerControl
{
    public Task StartAsync() => gate.Begin(Operation.Button(), CheckStart, server.StartAsync);

    // Always allowed, because SPT may be what is wrong.
    public Task StopAsync() => gate.Begin(Operation.Button(), () => { }, StopAsync);

    public Task RestartAsync() => gate.Begin(Operation.Button(), CheckStart, async ct =>
    {
        await StopAsync(ct);
        ct.ThrowIfCancellationRequested();
        await server.StartAsync(ct);
    });

    private async Task StopAsync(CancellationToken ct)
    {
        await server.StopAsync(ct);
        if (server.State != ServerState.Stopped) throw RefusedException.Conflict("SPT did not stop. See the log.");
    }

    private void CheckStart()
    {
        guard.RefuseWhileUndoIsUnfinished();
        if (fika.InstalledVersion() is null)
            throw RefusedException.Conflict("Fika is not installed yet, so SPT cannot be started.");
    }
}

/// <summary>Knows when the mods may be half changed, so that nothing may be started or changed.</summary>
internal sealed class StartGuard(ChangeRunner runner)
{
    public bool UndoIsUnfinished => runner.UndoUnfinished;

    public void RefuseWhileUndoIsUnfinished()
    {
        if (UndoIsUnfinished)
            throw RefusedException.Conflict("The last undo is not finished. Restart the container to try it again.");
    }
}
