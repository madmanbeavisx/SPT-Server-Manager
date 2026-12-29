namespace Manager.Core.Server;

/// <summary>
/// In the container SPT has a user of its own, so the root-owned helper <c>spt-ctl</c> starts and ends it (Strategy).
/// </summary>
public sealed class DockerSptControl(IProcessLauncher launcher, LogBuffer log, TimeProvider time) : ISptControl
{
    private const string Helper = "/usr/local/bin/spt-ctl";
    private static readonly TimeSpan OutputLimit = TimeSpan.FromSeconds(2);

    public ILaunchedProcess Start() => launcher.Start("sudo", Helper, "start");

    public Task AskToStopAsync(CancellationToken giveUp) => CallAsync("stop", giveUp);

    public Task KillAsync(CancellationToken giveUp) => CallAsync("kill", giveUp);

    private async Task CallAsync(string verb, CancellationToken giveUp)
    {
        try
        {
            var process = launcher.Start("sudo", Helper, verb);
            var output = process.ReadOutputAsync(line => log.AddFromManager($"spt-ctl {verb}: {line}"));
            int code;
            try
            {
                code = await process.Exited.WaitAsync(giveUp);
            }
            catch (OperationCanceledException)
            {
                process.Kill();
                log.AddFromManager($"spt-ctl {verb} did not return.");
                return;
            }
            await output.EndsWithinAsync(OutputLimit, time);
            if (output.Exception is { } trouble) log.AddFromManager($"Output could not be read: {trouble.GetBaseException().Message}");
            if (code != 0) log.AddFromManager($"spt-ctl {verb} failed with exit code {code}.");
        }
        catch (Exception e)
        {
            log.AddFromManager($"spt-ctl {verb} failed: {e.Message}");
        }
    }
}
