using System.Collections.Concurrent;
using Manager.Core;
using Manager.Core.Archives;
using Manager.Core.GitHub;

namespace Manager.Tests;

/// <summary>A GitHub in memory. The release added last is the newest one.</summary>
internal sealed class FakeGitHub(ManagerPaths paths) : IGitHub
{
    private readonly ConcurrentDictionary<string, List<(GitHubRelease Release, Dictionary<string, byte[]> Files)>> _repos = new();
    private Hold? _hold;

    /// <summary>The message of every answer while it is set.</summary>
    public string? Down { get; set; }

    /// <summary>What a download fails with, while releases still work.</summary>
    public string? DownloadTrouble { get; set; }

    /// <summary>What the releases say about themselves, by tag.</summary>
    public ConcurrentDictionary<string, string> Notes { get; } = new();

    public int Refreshes { get; private set; }
    public int AskedNow { get; private set; }

    /// <summary>Whether there is no newest release, because all are pre-releases.</summary>
    public bool OnlyPreReleases { get; set; }

    public void Release(string repo, string tag, params (string Name, byte[] File)[] archives) =>
        _repos.GetOrAdd(repo, _ => []).Add((
            new GitHubRelease(tag, archives.Select(a => new GitHubFile(a.Name, a.File.Length, null)).ToList(), new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero).AddDays(_repos[repo].Count)),
            archives.ToDictionary(a => a.Name, a => a.File)));

    /// <summary>Makes the next download wait.</summary>
    public Hold HoldDownload() => _hold = new Hold();

    public Task<GitHubRelease> GetReleaseAsync(string owner, string repo, string? tag, CancellationToken ct, bool askNow = false)
    {
        if (askNow) AskedNow++;
        var release = Find(owner, repo, tag).Release;
        return Task.FromResult(release with { Notes = Notes.GetValueOrDefault(release.Tag) });
    }

    public Task<IReadOnlyList<GitHubRelease>> GetReleasesAsync(string owner, string repo, CancellationToken ct)
    {
        Find(owner, repo, null);
        return Task.FromResult<IReadOnlyList<GitHubRelease>>(_repos[$"{owner}/{repo}"]
            .Select(r => r.Release with { Notes = Notes.GetValueOrDefault(r.Release.Tag) }).Reverse().ToList());
    }

    public async Task<string> DownloadAsync(GitHubSource source, CancellationToken ct)
    {
        var (_, files) = Find(source.Owner, source.Repo, source.Tag);
        if (_hold is { } hold) await hold.WaitAsync(ct);
        if (DownloadTrouble is { } trouble) throw new GitHubUnavailableException(trouble);
        Directory.CreateDirectory(paths.Uploads);
        var file = Path.Combine(paths.Uploads, Guid.NewGuid().ToString("N"));
        await File.WriteAllBytesAsync(file, files[source.File], ct);
        return file;
    }

    public void Refresh() => Refreshes++;

    private (GitHubRelease Release, Dictionary<string, byte[]> Files) Find(string owner, string repo, string? tag)
    {
        if (Down is { } down) throw new GitHubUnavailableException(down);
        var releases = _repos.GetValueOrDefault($"{owner}/{repo}") ?? throw new ModRefusedException($"{owner}/{repo} has no release.");
        if (tag is null && OnlyPreReleases) throw new NoReleaseException($"{owner}/{repo} has no release.");
        return tag is null ? releases[^1] : releases.Find(r => r.Release.Tag == tag) is { Release: not null } found ? found
            : throw new ModRefusedException($"{owner}/{repo} has no release {tag}, or is private.");
    }

    public sealed class Hold
    {
        private readonly TaskCompletionSource _started = new(), _released = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task Started => _started.Task.WaitAsync(TimeSpan.FromSeconds(10));
        public void Release() => _released.TrySetResult();

        public Task WaitAsync(CancellationToken ct)
        {
            _started.TrySetResult();
            return _released.Task.WaitAsync(ct);
        }
    }
}
