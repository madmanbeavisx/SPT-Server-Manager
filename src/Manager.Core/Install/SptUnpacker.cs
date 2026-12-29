using Manager.Core.Archives;
using SharpCompress.Common;

namespace Manager.Core.Install;

/// <summary>Takes the server out of SPT's release file, and leaves the files for the game.</summary>
public sealed class SptUnpacker(IArchiveReader reader)
{
    /// <summary>SPT 5.0.1 has 1.6 GB. Far more would be a broken file.</summary>
    public const long MaxBytes = 4L * 1024 * 1024 * 1024;

    // SPT 5.0.1 is packed with 256 MB. The library allows 64 MB, which stays the limit for mods.
    private const long MaxWindow = 512L * 1024 * 1024;

    private const string ServerFolder = "SPT_Runtime";

    /// <param name="archive">SPT's own file, with its checksum compared already.</param>
    /// <param name="target">A new folder.</param>
    public void Unpack(string archive, string target, Action<InstallProgress> progress, CancellationToken ct)
    {
        const string step = "Unpacking SPT";
        var targets = new Dictionary<string, string>();
        long total = 0, done = 0;
        foreach (var entry in reader.List(archive))
        {
            if (entry.IsLink || entry.IsProtected || ArchivePaths.Split(entry.Path) is not [ServerFolder, .. { Length: > 0 } rest]) continue;
            targets[entry.Path] = ArchivePaths.Resolve(target, Path.Combine(rest));
            total += entry.Size;
        }
        if (!targets.Values.Contains(Path.Combine(Path.GetFullPath(target), Server.SptProgram.Name)))
            throw new InstallFailedException($"SPT's download does not contain {Server.SptProgram.Name}. Get a newer version of this panel.");

        progress(new InstallProgress(step, 0, total));
        // The library has this only for the whole program.
        var usual = DictionarySizeLimits.Lzma2;
        DictionarySizeLimits.Lzma2 = MaxWindow;
        try
        {
            reader.Extract(archive, targets, written =>
            {
                ct.ThrowIfCancellationRequested();
                progress(new InstallProgress(step, done += written, total));
            });
        }
        finally
        {
            DictionarySizeLimits.Lzma2 = usual;
        }
        ct.ThrowIfCancellationRequested();
    }
}
