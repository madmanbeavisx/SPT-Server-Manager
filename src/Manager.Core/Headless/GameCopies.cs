namespace Manager.Core.Headless;

/// <param name="Version">The SPT version of the finished copy, or null if there is none.</param>
/// <param name="Current">Whether that is the version of this server.</param>
/// <param name="Done">Copied so far, in bytes.</param>
/// <param name="Error">Why the last copying did not work, or null.</param>
public sealed record CopyView(string? Version, bool Current, bool Copying, long Done, long Total, string? Error);

/// <summary>Makes the clients' shared copy of the game, one at a time and in the background, as it takes minutes.</summary>
/// <param name="versionOf">Reads the version of SPT's file in the game. Null for the usual way.</param>
/// <param name="driveOf">Tells about the drive a folder is on. Null for the usual way.</param>
public sealed class GameCopies(
    HeadlessStore store, string sptVersion, Func<string, string?>? versionOf = null, Func<string, Drive>? driveOf = null)
{
    private readonly Lock _lock = new();
    private bool _copying;
    private (long Done, long Total) _progress;
    private string? _error;

    public CopyView View(HeadlessList list)
    {
        var version = list.Folder is { } folder ? CopyIn(folder).Version : null;
        lock (_lock) return new CopyView(version, version == sptVersion, _copying, _progress.Done, _progress.Total, _error);
    }

    /// <summary>The finished copy, which has the same SPT as this server.</summary>
    public GameCopy Ready()
    {
        lock (_lock) if (_copying) throw new HeadlessRefusedException("The game is being copied. Try again when that is done.");
        var copy = store.Load().Folder is { } folder ? CopyIn(folder) : null;
        if (copy?.Version is not { } version) throw new HeadlessRefusedException("There is no copy of the game for the headless clients yet. Copy the game first.");
        return version == sptVersion ? copy
            : throw new HeadlessRefusedException($"The headless clients have SPT {version}, but this server has SPT {sptVersion}. Update your game, then click Copy the game again.");
    }

    public GameCopy CopyIn(string folder) => new(folder, driveOf);

    /// <summary>Begins to copy the game, or brings the copy up to date. No client may run until it is done.</summary>
    /// <param name="gameFolder">The user's own game, which is only read.</param>
    /// <param name="folder">Where the copy and the clients are to be.</param>
    /// <param name="then">Done after a copying that worked.</param>
    public void Begin(string gameFolder, string folder, Action then, CancellationToken ct)
    {
        (gameFolder, folder) = (Checked(gameFolder, "Choose the folder of your game, such as C:\\SPT."), Checked(folder, "Choose a folder for the headless clients, such as D:\\SPT-Headless."));
        var source = GameSource.Check(gameFolder, sptVersion, versionOf);
        lock (_lock)
        {
            if (_copying) throw new HeadlessRefusedException("The game is being copied already.");
            var list = store.Load();
            if (list.Clients.Count > 0 && !folder.Equals(list.Folder, StringComparison.OrdinalIgnoreCase))
                throw new HeadlessRefusedException("The headless clients are in the other folder. Remove them before you choose a new one.");
            store.Save(list with { Folder = folder, GameFolder = gameFolder });
            (_copying, _progress, _error) = (true, (0, 0), null);
        }
        _ = Task.Run(() => CopyAsync(source, CopyIn(folder), then, ct), CancellationToken.None);
    }

    private async Task CopyAsync(GameSource source, GameCopy copy, Action then, CancellationToken ct)
    {
        string? error = null;
        try
        {
            await copy.MakeAsync(source, new Steps(this), ct);
        }
        catch (Exception e)
        {
            error = ct.IsCancellationRequested ? "The manager was closed. Copy the game again, and it goes on where it was." : e.Message;
        }
        lock (_lock) (_copying, _error) = (false, error);
        if (error is null) then();
    }

    private static string Checked(string folder, string message)
    {
        folder = folder.Trim().Trim('"');
        if (!Path.IsPathFullyQualified(folder) || folder.StartsWith(@"\\", StringComparison.Ordinal) || folder.StartsWith("//", StringComparison.Ordinal))
            throw new HeadlessRefusedException(message);
        return Path.TrimEndingDirectorySeparator(Path.GetFullPath(folder));
    }

    /// <summary>Takes the progress at once and in order, which <see cref="Progress{T}"/> does not.</summary>
    private sealed class Steps(GameCopies copies) : IProgress<(long Done, long Total)>
    {
        public void Report((long Done, long Total) value)
        {
            lock (copies._lock) copies._progress = value;
        }
    }
}
