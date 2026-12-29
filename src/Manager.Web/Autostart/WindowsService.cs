using System.Runtime.Versioning;
using System.ServiceProcess;

namespace Manager.Web;

/// <summary>Lets Windows start and stop the manager as a service (Adapter).</summary>
/// <param name="run">Runs the manager until it is asked to stop.</param>
/// <param name="tell">Gets what went wrong, because a service has no window.</param>
[SupportedOSPlatform("windows")]
internal sealed class WindowsService(Func<CancellationToken, int> run, Action<Exception> tell) : ServiceBase
{
    private static readonly TimeSpan StopLimit = TimeSpan.FromSeconds(90);

    private readonly CancellationTokenSource _stop = new();
    private Task _running = Task.CompletedTask;

    public static int Run(Func<CancellationToken, int> run, Action<Exception> tell)
    {
        using var service = new WindowsService(run, tell) { ServiceName = WindowsAutostart.Name, CanShutdown = true };
        Run(service);
        return service.ExitCode;
    }

    protected override void OnStart(string[] args) => _running = Task.Factory.StartNew(() =>
    {
        try
        {
            ExitCode = run(_stop.Token);
        }
        catch (Exception e)
        {
            tell(e);
            ExitCode = 1;
        }
        if (!_stop.IsCancellationRequested) Stop();
    }, TaskCreationOptions.LongRunning);

    protected override void OnStop()
    {
        if (_running.Id == Task.CurrentId) return; // It ended by itself.
        RequestAdditionalTime(StopLimit);
        Close();
    }

    /// <summary>Windows gives about 5 seconds here, and more cannot be asked for.</summary>
    protected override void OnShutdown() => Close();

    private void Close()
    {
        _stop.Cancel();
        _running.Wait(StopLimit);
    }
}
