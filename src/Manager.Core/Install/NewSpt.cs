using Manager.Core.Server;

namespace Manager.Core.Install;

/// <summary>Sets up an SPT server that belongs to the manager.</summary>
/// <param name="freeSpace">How many bytes are free where a folder is.</param>
public sealed class NewSpt(string sptDir, string dataDir, SptSource source, Func<string, long> freeSpace)
{
    /// <summary>For the download and the unpacked server, with some room for backups.</summary>
    public const long NeededBytes = 4L * 1024 * 1024 * 1024;

    public string Folder => sptDir;
    public long DownloadBytes => source.File.Size;
    public long FreeBytes => freeSpace(sptDir);

    /// <summary>Whether the folder has an SPT already, from before the settings were deleted. It is used as it is.</summary>
    public bool IsThere => SptVersions.Installed(sptDir) is not null;

    public async Task SetUpAsync(Action<InstallProgress> progress, CancellationToken ct)
    {
        if (!IsThere)
        {
            if (Directory.Exists(sptDir) && Directory.EnumerateFileSystemEntries(sptDir).Any())
                throw new InstallFailedException($"There is something else in {sptDir}. Move it away, then try again.");
            if (FreeBytes is var free and < NeededBytes)
                throw new InstallFailedException($"SPT needs {Gb(NeededBytes)} of free space, and there is only {Gb(free)}.");

            var fresh = sptDir + ".new";
            await source.PutAsync(fresh, progress, ct);
            progress(new InstallProgress("Finishing"));
            OriginalConfigs.Keep(fresh, dataDir);
            Folders.Delete(sptDir); // Empty, or it would have been refused.
            await Folders.MoveAsync(fresh, sptDir);
        }
        else if (!OriginalConfigs.Exist(dataDir)) OriginalConfigs.Keep(sptDir, dataDir);
        ModList.SetAsideIfForeign(new ManagerPaths(sptDir, dataDir));
    }

    private static string Gb(long bytes) => FormattableString.Invariant($"{bytes / 1024.0 / 1024 / 1024:0.#} GB");
}

/// <summary>SPT's settings as they come with it, so that the user's changes can be told apart.</summary>
public static class OriginalConfigs
{
    public static string Folder(string dataDir) => Path.Combine(dataDir, "original-configs");

    public static bool Exist(string dataDir) => Directory.Exists(Folder(dataDir));

    public static void Keep(string sptDir, string dataDir)
    {
        Folders.Delete(Folder(dataDir));
        Folders.Copy(Path.Combine(sptDir, "SPT_Data", "configs"), Folder(dataDir));
    }
}
