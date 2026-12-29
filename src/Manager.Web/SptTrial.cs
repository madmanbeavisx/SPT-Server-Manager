using Manager.Core;
using Manager.Core.Mods;
using Manager.Core.Server;

namespace Manager.Web;

/// <summary>
/// The first start with another version of SPT. Until SPT runs with its mods, the container counts as unhealthy, so
/// that the updater goes back to the previous version. The page works all the same.
/// </summary>
internal sealed class SptTrial(ManagerPaths paths, ManagerSettings settings, IServerProcess server, BackupService backups, SptUpdates update)
{
    /// <summary>Of every version of the manager that did not write it down yet.</summary>
    private const string First = "5.0.0";

    private static readonly TimeSpan Limit = TimeSpan.FromMinutes(3);

    private volatile bool _open;
    private string? _backup;

    public bool IsOpen => _open;

    public bool IsHealthy => !_open || Works;

    private bool Works => server.State == ServerState.Running && !server.ModsRejected;

    /// <summary>Call before the web server listens, so that no health check comes first.</summary>
    public void Begin() => _open = update.IsTrying || (Last() is { } last && last != settings.SptVersion);

    /// <summary>Copies the profiles and mods while SPT does not run yet.</summary>
    public void BackUp(CancellationToken ct)
    {
        if (update.IsTrying && !update.NeedsBackup) return; // The new SPT may have written to the profiles since.
        _backup = backups.Create(ct);
        update.RememberBackup(_backup);
    }

    /// <summary>Waits until it is known whether SPT runs. Returns what to say if it does not.</summary>
    public async Task<string?> EndAsync(CancellationToken ct)
    {
        try
        {
            var runs = !_open || (await server.WaitUntilHealthyAsync(Limit, ct) && Works);
            if (!runs) ct.ThrowIfCancellationRequested(); // Closing the manager says nothing about SPT.
            if (!runs)
                return $"SPT {settings.SptVersion} does not run properly with these mods. See the log."
                    + (_backup is null ? "" : $" The profiles and mods from before are in {_backup}.");
            File.WriteAllText(paths.LastSpt, settings.SptVersion);
            _open = false;
        }
        catch (Exception e) when (e is OperationCanceledException or IOException or UnauthorizedAccessException)
        {
            // The next start tries it again.
        }
        return null;
    }

    // Null when there is nothing yet that could stop working.
    private string? Last()
    {
        try
        {
            if (File.Exists(paths.LastSpt)) return File.ReadAllText(paths.LastSpt).Trim();
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
        }
        return File.Exists(paths.ModsJson) ? First : null;
    }
}
