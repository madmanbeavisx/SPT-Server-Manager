namespace Manager.Core.Archives;

/// <summary>One file in an archive, as the archive describes it. Folders are not listed.</summary>
public record ArchiveEntry(string Path, long Size, bool IsLink, bool IsProtected = false);
