using Manager.Core.Archives;
using Manager.Core.Forge;
using Manager.Core.Mods;

namespace Manager.Web;

/// <summary>Version is null when unknown. Server and Client are both null when the file list is unknown.</summary>
internal sealed record SearchRow(
    int Id, string Name, string Teaser, string Url, string? Version, bool? Server, bool? Client, string Fika, bool Installed);

internal interface IModSearch
{
    Task<IReadOnlyList<SearchRow>> SearchAsync(string text, CancellationToken ct);
}

/// <summary>Finds mods on the Forge for the running SPT version. Fika is built in, so its own mods are left out.</summary>
internal sealed class ModSearch(
    IForgeClient forge, IModStore store, FileSides sides, ManagerSettings settings, TimeProvider time) : IModSearch
{
    public async Task<IReadOnlyList<SearchRow>> SearchAsync(string text, CancellationToken ct)
    {
        try
        {
            return await FindAsync(text, ct);
        }
        catch (ForgeUnavailableException e)
        {
            throw new RefusedException(StatusCodes.Status503ServiceUnavailable, e.Message + " Use a GitHub link or upload the mod.");
        }
    }

    private Task<IReadOnlyList<SearchRow>> FindAsync(string text, CancellationToken ct) =>
        ForgeLimit.RunAsync<IReadOnlyList<SearchRow>>(ForgeLimit.Usual, time, ct, async limited =>
        {
            var found = await forge.SearchAsync(text, settings.SptVersion, limited);
            var installed = store.Load().Select(m => m.ModId).ToHashSet();
            return await Task.WhenAll(found.Where(m => !FikaMods.Contains(m.Id)).Select(async mod =>
            {
                var parts = mod.Version is { } version ? await sides.GetAsync(mod.Id, version.Id, limited) : null;
                return new SearchRow(mod.Id, mod.Name, mod.Teaser, mod.Url, mod.Version?.Version, parts?.Server, parts?.Client,
                    mod.Version?.FikaCompatibility is "compatible" or "incompatible" ? mod.Version.FikaCompatibility : "unknown",
                    installed.Contains(mod.Id));
            }));
        });
}

/// <summary>Tells from the Forge's file lists whether releases have server and client files (Cache-aside).</summary>
internal sealed class FileSides(IForgeClient forge, TimeProvider time, ILogger<FileSides> log)
{
    private const int Most = 500;
    private static readonly TimeSpan Life = TimeSpan.FromDays(7); // The files of a release do not change.

    private readonly Lock _lock = new();
    private readonly Dictionary<int, (DateTimeOffset Until, (bool Server, bool Client) Sides)> _known = [];
    private readonly SemaphoreSlim _four = new(4, 4);

    /// <summary>Null when the list cannot be had, or not in time.</summary>
    public async Task<(bool Server, bool Client)?> GetAsync(int modId, int versionId, CancellationToken ct)
    {
        lock (_lock)
            if (_known.TryGetValue(versionId, out var known) && time.GetUtcNow() < known.Until)
                return known.Sides;

        try
        {
            IReadOnlyList<string> files;
            await _four.WaitAsync(ct);
            try
            {
                files = await forge.GetFilesAsync(modId, versionId, ct);
            }
            finally
            {
                _four.Release();
            }
            if (files.Count == 0) return null;
            var sides = ModArchive.Sides(files);
            Keep(versionId, sides);
            return sides;
        }
        catch (Exception e) when (e is ForgeUnavailableException or OperationCanceledException or ModRefusedException)
        {
            return null;
        }
        catch (Exception e)
        {
            log.LogError(e, "A file list could not be read.");
            return null;
        }
    }

    private void Keep(int versionId, (bool, bool) sides)
    {
        lock (_lock)
        {
            if (_known.Count >= Most) _known.Remove(_known.MinBy(k => k.Value.Until).Key);
            _known[versionId] = (time.GetUtcNow() + Life, sides);
        }
    }
}
