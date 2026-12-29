using System.Runtime.InteropServices;

namespace Manager.Web;

/// <summary>
/// Closes the manager, and with it SPT, when its window is closed or the user signs out. ASP.NET Core only knows Ctrl+C
/// and being asked to end. Windows ends the program about five seconds later, or as soon as the handler returns.
/// </summary>
internal sealed class ClosingSignals(IHostApplicationLifetime lifetime) : IHostedService, IDisposable
{
    private readonly List<PosixSignalRegistration> _registrations = [];
    private readonly ManualResetEventSlim _stopped = new();

    public Task StartAsync(CancellationToken ct)
    {
        lifetime.ApplicationStopped.Register(_stopped.Set);
        _registrations.Add(PosixSignalRegistration.Create(PosixSignal.SIGHUP, OnSignal));
        // On Windows this is the computer shutting down.
        if (OperatingSystem.IsWindows()) _registrations.Add(PosixSignalRegistration.Create(PosixSignal.SIGTERM, OnSignal));
        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken ct) => Task.CompletedTask;

    public void Dispose()
    {
        foreach (var registration in _registrations) registration.Dispose();
    }

    private void OnSignal(PosixSignalContext context)
    {
        context.Cancel = true;
        lifetime.StopApplication();
        if (OperatingSystem.IsWindows()) _stopped.Wait();
    }
}
