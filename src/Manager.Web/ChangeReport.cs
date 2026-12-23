namespace Manager.Web;

/// <summary>Runs background work and keeps its error for the page, so that no exception is lost.</summary>
internal sealed class ChangeReport(OperationGate gate, UserText text, ILogger<ChangeReport> log)
{
    public string? Clean(string? message) => message is null ? null : text.Clean(message);

    /// <summary>False if it failed.</summary>
    public async Task<bool> RunAsync(Func<Task> work, string before = "")
    {
        try
        {
            await work();
            return true;
        }
        catch (Exception e)
        {
            gate.LastError = before + (e is OperationCanceledException ? "The manager closed during the change." : text.Describe(e).Text);
            log.LogError(e, "Work in the background failed.");
            return false;
        }
    }
}
