using System.Text.Json;
using Manager.Core.Mods;
using Manager.Core.Server;

namespace Manager.Core.Headless;

/// <param name="Format">Such as NTFS.</param>
public sealed record Drive(string Format, long Free);

/// <summary>
/// The one copy of the game that all headless clients share, in a folder of its own. It counts only once
/// <c>ready.json</c> is there, which is written last.
/// </summary>
/// <param name="driveOf">Tells about the drive a folder is on. Null for the usual way.</param>
public sealed class GameCopy(string headlessFolder, Func<string, Drive>? driveOf = null)
{
    internal const string BaseName = "base";
    private const long Spare = 5L * 1024 * 1024 * 1024; // For a few clients.
    private const int AtOnce = 4;

    private sealed record Ready(string Version, Guid Stamp, int Files);

    public string Folder { get; } = Path.Combine(headlessFolder, "shared");
    public string Clients { get; } = Path.Combine(headlessFolder, "clients");

    /// <summary>The part that is shared and never changes.</summary>
    public string Data => Path.Combine(Folder, GameSource.Data);

    /// <summary>The part that every client gets a copy of.</summary>
    public string Base => Path.Combine(Folder, BaseName);

    public bool IsReady => Read() is not null;
    public string? Version => Read()?.Version;

    /// <summary>Another one after every copying, or null while there is no copy.</summary>
    internal Guid? Stamp => Read()?.Stamp;

    private string OwnFile => Path.Combine(Folder, "headless-clients.txt");
    private string ReadyFile => Path.Combine(Folder, "ready.json");

    /// <summary>
    /// Makes the copy, or brings it up to date. Only files that differ are copied, so a cancelled one goes on where it
    /// was. No client may run meanwhile.
    /// </summary>
    public async Task MakeAsync(GameSource source, IProgress<(long Done, long Total)> progress, CancellationToken ct)
    {
        if (IsIn(headlessFolder, source.Folder) || IsIn(source.Folder, headlessFolder))
            throw new HeadlessRefusedException("Choose a folder outside of the game's folder for the headless clients.");
        // Whatever does not belong in the folder is deleted, so it must be ours.
        if (Directory.Exists(Folder) && !File.Exists(OwnFile) && Directory.EnumerateFileSystemEntries(Folder).Any())
            throw new HeadlessRefusedException("There is a folder “shared” already that is not from this panel. Choose another folder for the headless clients.");
        var drive = DriveOf(headlessFolder);
        if (drive.Format != "NTFS")
            throw new HeadlessRefusedException($"The headless clients need a drive with NTFS, but this one has {drive.Format}. Choose a folder on another drive.");

        var files = await Task.Run(source.List, ct);
        var missing = files.Where(file => !IsThere(file)).ToList();
        var total = missing.Sum(file => file.Size);
        if (total > 0 && drive.Free - Spare < total)
            throw new HeadlessRefusedException($"The copy needs {Gigabytes(total + Spare)} GB, but this drive has only {Gigabytes(drive.Free)} GB free.");

        Directory.CreateDirectory(Folder);
        File.WriteAllText(OwnFile, "The SPT Server Manager made this copy of the game for its headless clients. Other files here are deleted.\n");
        File.Delete(ReadyFile);
        RemoveOthers(files);
        foreach (var folder in files.Select(file => Path.GetDirectoryName(Target(file))!).Distinct()) Directory.CreateDirectory(folder);

        var (done, turn) = (0L, new Lock());
        progress.Report((0, total));
        await Parallel.ForEachAsync(missing, new ParallelOptions { MaxDegreeOfParallelism = AtOnce, CancellationToken = ct }, async (file, stop) =>
            await CopyAsync(file, bytes =>
            {
                lock (turn) progress.Report((done += bytes, total));
            }, stop));
        ct.ThrowIfCancellationRequested();
        ConfigFiles.Replace(ReadyFile, JsonSerializer.SerializeToUtf8Bytes(new Ready(source.Version, Guid.NewGuid(), files.Count)));
    }

    private async Task CopyAsync(GameFile file, Action<long> copied, CancellationToken ct)
    {
        var (to, part) = (Target(file), Target(file) + ".part");
        await using (var source = new FileStream(file.From, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 1, FileOptions.Asynchronous | FileOptions.SequentialScan))
        await using (var target = new FileStream(part, FileMode.Create, FileAccess.Write, FileShare.None, 1, FileOptions.Asynchronous))
        {
            var buffer = new byte[1024 * 1024];
            for (int read; (read = await source.ReadAsync(buffer, ct)) > 0; copied(read)) await target.WriteAsync(buffer.AsMemory(0, read), ct);
        }
        File.SetLastWriteTimeUtc(part, file.Changed);
        File.Move(part, to, overwrite: true); // Only now it has its name, so a file with that name is a whole one.
    }

    private void RemoveOthers(List<GameFile> files)
    {
        var wanted = files.Select(Target).Append(OwnFile).ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var file in Directory.EnumerateFiles(Folder, "*", SearchOption.AllDirectories).Where(file => !wanted.Contains(file)).ToList()) File.Delete(file);
        // Empty ones too: clients get a link for every folder here, which cannot be made where they have one of their own.
        foreach (var folder in Directory.EnumerateDirectories(Folder, "*", SearchOption.AllDirectories).OrderByDescending(folder => folder.Length).ToList())
            if (!Directory.EnumerateFileSystemEntries(folder).Any()) Directory.Delete(folder);
    }

    private bool IsThere(GameFile file) =>
        new FileInfo(Target(file)) is { Exists: true } there && there.Length == file.Size && there.LastWriteTimeUtc == file.Changed;

    private string Target(GameFile file) => Path.Combine(Folder, file.To);

    private Ready? Read()
    {
        try
        {
            return File.Exists(ReadyFile) ? JsonSerializer.Deserialize<Ready>(File.ReadAllBytes(ReadyFile)) : null;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException)
        {
            return null;
        }
    }

    private Drive DriveOf(string folder)
    {
        if (driveOf is not null) return driveOf(folder);
        try
        {
            var drive = new DriveInfo(Path.GetPathRoot(Path.GetFullPath(folder))!);
            return new Drive(drive.DriveFormat, drive.AvailableFreeSpace);
        }
        catch (Exception e) when (e is ArgumentException or IOException or UnauthorizedAccessException)
        {
            throw new HeadlessRefusedException("The folder for the headless clients must be on a drive of this computer.");
        }
    }

    private static bool IsIn(string path, string folder)
    {
        var (inner, outer) = (Path.GetFullPath(path) + Path.DirectorySeparatorChar, Path.GetFullPath(folder) + Path.DirectorySeparatorChar);
        return inner.StartsWith(outer, StringComparison.OrdinalIgnoreCase);
    }

    private static long Gigabytes(long bytes) => (long)Math.Ceiling(bytes / (1024.0 * 1024 * 1024));
}
