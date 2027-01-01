namespace Manager.Core.Forge;

/// <summary>What the manager needs from the Forge. Facade: callers never see the Forge's API format.</summary>
public interface IForgeClient
{
    Task<IReadOnlyList<ForgeMod>> SearchAsync(string text, string sptVersion, CancellationToken ct);

    /// <summary>Gets a mod with the newest release that fits, or with the named release if that one fits.</summary>
    Task<ForgeMod> GetModAsync(int modId, string sptVersion, string? version, CancellationToken ct);

    Task<IReadOnlyList<string>> GetFilesAsync(int modId, int versionId, CancellationToken ct);

    Task<IReadOnlyList<ForgeDependency>> GetDependenciesAsync(int modId, string version, string sptVersion, CancellationToken ct);

    /// <summary>The same for several mods and their versions, in one request. A mod that the Forge does not know is missing.</summary>
    Task<IReadOnlyDictionary<int, IReadOnlyList<ForgeDependency>>> GetDependenciesAsync(
        IReadOnlyDictionary<int, string> mods, string sptVersion, CancellationToken ct);

    /// <summary>For each mod that this version needs, all the versions of it that suit it.</summary>
    Task<IReadOnlyDictionary<int, IReadOnlyList<string>>> GetAcceptedAsync(int modId, string version, CancellationToken ct);

    /// <summary>What is new in the last releases of a mod.</summary>
    Task<IReadOnlyList<ReleaseNotes>> GetNotesAsync(int modId, CancellationToken ct);

    /// <summary>The newest released SPT that the Forge knows, or null.</summary>
    Task<SptRelease?> GetNewestSptAsync(CancellationToken ct);

    Task<UpdateReport> GetUpdatesAsync(IReadOnlyDictionary<int, string> installed, string sptVersion, CancellationToken ct);

    /// <summary>Has answers older than a minute asked for again. For a user who does not want to wait.</summary>
    void Refresh();

    /// <summary>Downloads a release, or reuses a finished download, and returns the file's path.</summary>
    Task<string> DownloadAsync(int modId, ForgeVersion version, CancellationToken ct);
}
