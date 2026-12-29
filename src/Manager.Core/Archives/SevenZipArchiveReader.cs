using SharpCompress.Archives.SevenZip;
using SharpCompress.Common;

namespace Manager.Core.Archives;

/// <summary>7z files (Strategy).</summary>
public sealed class SevenZipArchiveReader(long maxBytes = ModArchive.MaxBytes) : IArchiveReader
{
    public bool CanRead(ReadOnlySpan<byte> header) => header.StartsWith((ReadOnlySpan<byte>)[0x37, 0x7A, 0xBC, 0xAF, 0x27, 0x1C]);

    public IReadOnlyList<ArchiveEntry> List(string file)
    {
        try
        {
            using var archive = SevenZipArchive.OpenArchive(file);
            return archive.Entries
                .Cast<SevenZipArchiveEntry>()
                .Where(e => !e.IsDirectory)
                .Select(e => new ArchiveEntry(e.Key!, e.Size, IsLink(e), e.IsEncrypted))
                .ToList();
        }
        catch (CryptographicException)
        {
            throw new ModRefusedException(ModArchive.Protected); // Even its list of files is.
        }
    }

    public void Extract(string file, IReadOnlyDictionary<string, string> entryToTarget, Action<int>? written = null)
    {
        var budget = new ByteBudget(maxBytes, written);
        using var archive = SevenZipArchive.OpenArchive(file);
        // Read in one pass: 7z files are often solid, where opening entries one by one starts over each time.
        using var reader = archive.ExtractAllEntries();
        while (reader.MoveToNextEntry())
        {
            if (reader.Entry.IsDirectory || !entryToTarget.TryGetValue(reader.Entry.Key!, out var target)) continue;
            using var from = reader.OpenEntryStream();
            budget.Write(from, target);
        }
    }

    // A Windows reparse point, or a Unix link mode stored by p7zip (flagged with 0x8000).
    // SharpCompress keeps the Unix mode only in ExtendedAttrib; Attrib has it cut off.
    private static bool IsLink(SevenZipArchiveEntry entry)
    {
        var attributes = entry.ExtendedAttrib ?? entry.Attrib ?? 0;
        return (attributes & 0x400) != 0
            || ((attributes & 0x8000) != 0 && ((attributes >> 16) & 0xF000) == 0xA000);
    }
}
