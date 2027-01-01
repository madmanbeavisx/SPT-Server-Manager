using Manager.Core.Archives;
using Manager.Core.GitHub;
using Manager.Core.Mods;

namespace Manager.Core.Headless;

/// <summary>Fika's own plugin for headless clients. Gets the newest one from GitHub and keeps it in a folder.</summary>
public sealed class HeadlessPlugin(IGitHub gitHub, ModArchive archives, string folder)
{
    private const string Owner = "project-fika", Repo = "Fika-Headless", Dll = "Fika.Headless.dll";

    private readonly SemaphoreSlim _turn = new(1, 1);

    /// <summary>Returns where the plugin is. Without GitHub that is the one from before.</summary>
    public async Task<string> EnsureAsync(CancellationToken ct)
    {
        await _turn.WaitAsync(ct);
        try
        {
            return await NewestAsync(ct);
        }
        catch (Exception e) when (e is GitHubUnavailableException or ModRefusedException or HttpRequestException)
        {
            return Kept() ?? throw new HeadlessRefusedException("Fika's plugin for headless clients could not be downloaded. " + e.Message);
        }
        finally
        {
            _turn.Release();
        }
    }

    private async Task<string> NewestAsync(CancellationToken ct)
    {
        var release = await gitHub.GetReleaseAsync(Owner, Repo, null, ct);
        var home = Path.Combine(folder, string.Concat(release.Tag.Select(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '-' ? c : '_')));
        var dll = Path.Combine(home, Dll);
        if (File.Exists(dll)) return dll;

        var file = release.Archives.FirstOrDefault(a => a.Name.StartsWith("Fika.Headless", StringComparison.OrdinalIgnoreCase))
            ?? throw new ModRefusedException($"The release {release.Tag} has no plugin.");
        var archive = await gitHub.DownloadAsync(new GitHubSource(Owner, Repo, release.Tag, file.Name), ct);
        var unpacked = Path.Combine(folder, "." + Path.GetRandomFileName());
        try
        {
            var layout = archives.Inspect(archive);
            if (layout.Client.FirstOrDefault(entry => entry.Value.EndsWith("/" + Dll, StringComparison.OrdinalIgnoreCase)) is not { Value: { } path })
                throw new ModRefusedException($"The release {release.Tag} has no {Dll}.");
            archives.Extract(archive, layout, Path.Combine(unpacked, "server"), unpacked);
            Directory.CreateDirectory(home);
            File.Move(Path.Combine(unpacked, path), dll); // Whole or not at all.
        }
        finally
        {
            File.Delete(archive);
            LinkSafeFiles.Delete(unpacked);
        }
        return dll;
    }

    /// <summary>The one that was downloaded last.</summary>
    private string? Kept() => !Directory.Exists(folder) ? null
        : Directory.EnumerateDirectories(folder).Select(home => new FileInfo(Path.Combine(home, Dll))).Where(dll => dll.Exists)
            .MaxBy(dll => dll.Directory!.CreationTimeUtc)?.FullName;
}
