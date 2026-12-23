namespace Manager.Core.Archives;

/// <summary>Reads one archive format (Strategy).</summary>
public interface IArchiveReader
{
    /// <summary>True when the first bytes of a file are this reader's format.</summary>
    bool CanRead(ReadOnlySpan<byte> header);

    IReadOnlyList<ArchiveEntry> List(string file);

    /// <summary>Writes the named entries to the given files. It does not check the target paths.</summary>
    void Extract(string file, IReadOnlyDictionary<string, string> entryToTarget);
}
