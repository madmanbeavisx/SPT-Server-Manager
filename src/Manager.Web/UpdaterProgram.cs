using System.Runtime.InteropServices;
using Manager.Core.Updates;

namespace Manager.Web;

/// <summary>What the image does in the updater's container, instead of the manager. It listens on no port.</summary>
internal static class UpdaterProgram
{
    public const string Argument = "updater";

    public static async Task<int> RunAsync()
    {
        if (Environment.GetEnvironmentVariable("UPDATER_DIR") is not { Length: > 0 } folder || !File.Exists(DockerEngine.Socket))
        {
            Console.Error.WriteLine($"The updater needs {DockerEngine.Socket}. See compose.yaml.");
            return 1;
        }
        using var closing = new CancellationTokenSource();
        using var stop = PosixSignalRegistration.Create(PosixSignal.SIGTERM, signal =>
        {
            signal.Cancel = true;
            closing.Cancel();
        });
        using var http = DockerEngine.CreateClient();
        // Docker names a container's computer after its ID.
        var updater = new PanelUpdater(
            new DockerEngine(http), new UpdaterMailbox(folder, TimeProvider.System), Environment.MachineName, TimeProvider.System);
        Console.WriteLine("The updater waits for the button on the manager's page.");
        await updater.RunAsync(Console.WriteLine, closing.Token);
        return 0;
    }
}
