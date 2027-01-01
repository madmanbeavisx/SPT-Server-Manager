using Manager.Core.Archives;
using static Manager.Core.Mods.LinkSafeFiles;

namespace Manager.Core.Mods;

/// <summary>
/// Holds uploaded archives until they are installed or no longer wanted. Deleting never fails: what stays is
/// cleared at the next start.
/// </summary>
public class UploadFolder(ManagerPaths paths, Action<string> log, long limit = UploadFolder.MaxBytes)
{
    public const long MaxBytes = 1073741824;
    public const string TooLarge = "The file is over 1 GB.";

    /// <summary>Returns the new file. Nothing is kept if this fails.</summary>
    public async Task<string> SaveAsync(Stream upload, CancellationToken ct)
    {
        Directory.CreateDirectory(paths.Uploads);
        var file = Path.Combine(paths.Uploads, Guid.NewGuid().ToString("N"));
        try
        {
            await using var target = new FileStream(file, FileMode.CreateNew, FileAccess.Write);
            var buffer = new byte[81920];
            var left = limit;
            int count;
            while ((count = await upload.ReadAsync(buffer, ct)) > 0)
            {
                if ((left -= count) < 0) throw new ModRefusedException(TooLarge);
                await target.WriteAsync(buffer.AsMemory(0, count), ct);
            }
        }
        catch
        {
            Delete(file);
            throw;
        }
        return file;
    }

    /// <summary>Deletes the uploads that a plan would have installed, but not those of the queue.</summary>
    public void Delete(ChangePlan plan)
    {
        foreach (var change in plan.Changes)
            if (Holds(change)) Delete(change.Upload!.File);
    }

    /// <summary>Whether the change has an archive here. Those of the queue are not.</summary>
    public bool Holds(ModChange change) =>
        change.Upload is { } upload && Path.GetFullPath(upload.File) == Path.GetFullPath(Path.Combine(paths.Uploads, Path.GetFileName(upload.File)));

    public void Delete(string file) => Try(file, () => File.Delete(file));

    /// <summary>Call only before anything can be uploaded.</summary>
    public void Clear() => Try(paths.Uploads, () => LinkSafeFiles.Delete(paths.Uploads));

    private void Try(string path, Action action)
    {
        try
        {
            action();
        }
        catch (Exception e)
        {
            log($"{path} could not be deleted: {e.Message}");
        }
    }
}
