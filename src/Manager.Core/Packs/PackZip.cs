using System.IO.Compression;
using System.Text;
using System.Text.Json;
using Manager.Core.Mods;
using Manager.Core.Server;

namespace Manager.Core.Packs;

/// <summary>
/// Writes the zip of the player pack. Compressing all client mods takes long, so what did not change is taken over from
/// the last pack as it is. Notes next to the pack tell what is in it.
/// </summary>
/// <param name="file">The pack.</param>
/// <param name="notes">Where the notes are. Without them, or with wrong ones, everything is compressed.</param>
internal sealed class PackZip(string file, string notes)
{
    /// <summary>A zip that is changed is held in memory from the first change on, so that part must be small.</summary>
    private const long MostInMemory = 64 * 1024 * 1024;

    private const string NewLine = "\r\n"; // Players use Windows.

    private sealed record Entry(string Name, string Source, long Length, DateTime Changed);
    private sealed record Notes(long Length, DateTime Written, IReadOnlyList<Entry> Entries);

    /// <summary>Writes the new pack to <paramref name="target"/>. Returns what to call once it is in its place.</summary>
    public Action Write(string target, ClientFileSet contents, IReadOnlyList<(string Name, IEnumerable<string> Lines)> texts)
    {
        var entries = new List<Entry>();
        contents.Each((source, parts) =>
        {
            var info = new FileInfo(source);
            entries.Add(new Entry(string.Join('/', parts), source, info.Length, info.LastWriteTimeUtc)); // Fails if it is gone.
        });

        var kept = Kept(entries);
        if (kept > 0) File.Copy(file, target, overwrite: true);
        using (var zip = kept > 0 ? ZipFile.Open(target, ZipArchiveMode.Update) : new ZipArchive(File.Create(target), ZipArchiveMode.Create))
        {
            if (kept > 0) foreach (var old in zip.Entries.Skip(kept).ToList()) old.Delete();
            foreach (var entry in entries.Skip(kept)) zip.CreateEntryFromFile(entry.Source, entry.Name);
            foreach (var (name, lines) in texts)
            {
                using var writer = new StreamWriter(zip.CreateEntry(name).Open(), new UTF8Encoding(false));
                foreach (var line in lines) writer.Write(line + NewLine);
            }
        }
        return () =>
        {
            try
            {
                var pack = new FileInfo(file);
                ConfigFiles.Replace(notes, JsonSerializer.SerializeToUtf8Bytes(new Notes(pack.Length, pack.LastWriteTimeUtc, entries)));
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                // The pack is fine, and the next one is made all new.
            }
        };
    }

    /// <summary>How many files at the start of the last pack are still right, or 0 if it is better to make it all new.</summary>
    private int Kept(List<Entry> entries)
    {
        try
        {
            var pack = new FileInfo(file);
            if (!pack.Exists || !File.Exists(notes) || JsonSerializer.Deserialize<Notes>(File.ReadAllBytes(notes)) is not { Entries: { } before } last
                || last.Length != pack.Length || last.Written != pack.LastWriteTimeUtc) return 0;
            var kept = entries.Zip(before).TakeWhile(pair => pair.First == pair.Second).Count();
            if (entries.Skip(kept).Sum(entry => entry.Length) > MostInMemory) return 0;
            using var zip = ZipFile.OpenRead(file);
            return zip.Entries.Skip(kept).Sum(entry => entry.CompressedLength) > MostInMemory ? 0 : kept;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException or InvalidDataException)
        {
            return 0;
        }
    }
}
