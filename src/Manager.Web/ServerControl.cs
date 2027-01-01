using Manager.Core.Mods;
using Manager.Core.Server;

namespace Manager.Web;

/// <summary>The three server buttons. Each returns when it is done.</summary>
internal interface IServerControl
{
    Task StartAsync();

    /// <param name="by">Who does it, for the announcement.</param>
    Task StopAsync(string by = "the panel");

    /// <inheritdoc cref="StopAsync"/>
    Task RestartAsync(string by = "the panel");
}

internal sealed class ServerControl(OperationGate gate, IServerProcess server, IFikaSetup fika, StartGuard guard, StartupWork startup) : IServerControl
{
    public Task StartAsync()
    {
        if (!guard.Leftover) return gate.Begin(Operation.Button(), CheckStart, server.StartAsync);
        // What the start of the manager left undone. The page shows its steps, so nobody waits for it here.
        _ = startup.Begin(() =>
        {
            if (server.State != ServerState.Stopped) throw RefusedException.Conflict(StartGuard.LeftoverText);
            guard.Leftover = false;
            gate.LastError = null;
        });
        return Task.CompletedTask;
    }

    // Always allowed, because SPT may be what is wrong.
    public Task StopAsync(string by) => gate.Begin(Operation.Button(by), () => { }, StopAsync);

    public Task RestartAsync(string by) => gate.Begin(Operation.Button(by), CheckStart, async ct =>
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
    public const string LeftoverText = "SPT is still running from before the manager was started. Click Stop, then Start.";

    private volatile bool _leftover;

    /// <summary>Whether SPT ran already when the manager was started, and what comes before a start is still to be done.</summary>
    public bool Leftover { get => _leftover; set => _leftover = value; }

    public bool UndoIsUnfinished => runner.UndoUnfinished;

    public void RefuseWhileUndoIsUnfinished()
    {
        if (Leftover) throw RefusedException.Conflict(LeftoverText);
        if (UndoIsUnfinished)
            throw RefusedException.Conflict("The last undo is not finished. Restart the manager to try it again.");
    }
}
