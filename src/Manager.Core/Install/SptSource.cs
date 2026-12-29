using Manager.Core.Updates;

namespace Manager.Core.Install;

/// <summary>Puts a fresh SPT server into a folder of its own (Facade).</summary>
public sealed class SptSource(SptFile file, SptDownload download, SptUnpacker unpacker, string dataDir)
{
    public SptFile File => file;

    /// <summary>If it fails, there is no such folder.</summary>
    public async Task PutAsync(string folder, Action<InstallProgress> progress, CancellationToken ct)
    {
        var archive = Path.Combine(dataDir, "spt-download.7z");
        var profiles = Path.Combine(folder, "user", "profiles");
        if (Directory.Exists(profiles) && Directory.EnumerateFiles(profiles, "*.json").Any())
            throw new InstallFailedException($"There are profiles in {profiles}. Move the folder \"user\" that they are in to a safe place first.");
        Folders.Delete(folder); // Left by a stop in the middle.
        Directory.CreateDirectory(dataDir);
        try
        {
            await download.GetAsync(file, archive, progress, ct);
            Directory.CreateDirectory(folder);
            await Task.Run(() => unpacker.Unpack(archive, folder, progress, ct), CancellationToken.None);
        }
        catch
        {
            Folders.Delete(folder);
            throw;
        }
        finally
        {
            System.IO.File.Delete(archive);
        }
    }
}
