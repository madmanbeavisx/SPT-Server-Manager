namespace Manager.Core.Updates;

/// <summary>SPT's own release file on GitHub, which has the server for Windows and Linux.</summary>
/// <param name="Sha256">In small letters.</param>
public sealed record SptFile(string Url, long Size, string Sha256);

public interface ISptFiles
{
    /// <summary>Null if this version has none, or none that can be checked.</summary>
    Task<SptFile?> FileAsync(string version, CancellationToken ct);
}
