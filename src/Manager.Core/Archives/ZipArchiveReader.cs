using System.IO.Compression;

namespace Manager.Core.Archives;

/// <summary>Zip files (Strategy).</summary>
public sealed class ZipArchiveReader(long maxBytes = ModArchive.MaxBytes) : IArchiveReader
{
    public bool CanRead(ReadOnlySpan<byte> header) =>
        header.StartsWith("PK\x03\x04"u8) || header.StartsWith("PK\x05\x06"u8);

    public IReadOnlyList<ArchiveEntry> List(string file)
    {
        using var zip = ZipFile.OpenRead(file);
        return zip.Entries
            .Where(e => IsLink(e) || !IsFolder(e))
            .Select(e => new ArchiveEntry(e.FullName, e.Length, IsLink(e), e.IsEncrypted))
            .ToList();
    }

    public void Extract(string file, IReadOnlyDictionary<string, string> entryToTarget, Action<int>? written = null)
    {
        var budget = new ByteBudget(maxBytes, written);
        using var zip = ZipFile.OpenRead(file);
        foreach (var entry in zip.Entries)
        {
            if (!entryToTarget.TryGetValue(entry.FullName, out var target)) continue;
            using var from = entry.Open();
            budget.Write(from, target);
        }
    }

    // Zips made on Linux keep the Unix file mode in the upper 16 bits.
    private static bool IsLink(ZipArchiveEntry entry) => ((entry.ExternalAttributes >> 16) & 0xF000) == 0xA000;

    private static bool IsFolder(ZipArchiveEntry entry) =>
        entry.Length == 0 && (entry.FullName.EndsWith('/') || entry.FullName.EndsWith('\\'));
}
