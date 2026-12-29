using Manager.Core.Forge;
using Manager.Core.Mods;

namespace Manager.Core.Updates;

/// <summary>The released versions of SPT's container image.</summary>
public interface ISptImages
{
    Task<IReadOnlyList<string>> VersionsAsync(CancellationToken ct);

    /// <summary>The exact image behind a version, as "sha256:...".</summary>
    Task<string> DigestAsync(string version, CancellationToken ct);
}

/// <param name="Next">A pair to test and publish, or null.</param>
/// <param name="Waiting">Why a newer SPT is not in it yet, or null.</param>
/// <param name="Big">Jumps that somebody has to look at first, such as "SPT 5.1.0".</param>
public sealed record PairNews(TestedPair? Next, string? Waiting, IReadOnlyList<string> Big);

/// <summary>
/// Finds the next pair of SPT and Fika. Small steps only: SPT keeps its first two numbers, and Fika its first. A new
/// SPT waits until there is a Fika for it.
/// </summary>
public sealed class PairFinder(ISptImages images, ISptFiles files, IForgeClient forge)
{
    private static readonly IComparer<string> Order = ModVersionOrder.Instance;

    public async Task<PairNews> FindAsync(TestedPair now, CancellationToken ct)
    {
        // Leaves out names such as "5", "latest" and "5.0.0-BEM-20261222".
        var newer = (await images.VersionsAsync(ct))
            .Where(v => v.Split('.') is { Length: 3 } parts && parts.All(p => p.Length > 0 && p.All(char.IsAsciiDigit)) && Order.Compare(v, now.Spt) > 0)
            .OrderByDescending(v => v, Order).ToList();
        var big = newer.Where(v => !SameStart(v, now.Spt, 2)).Take(1).Select(v => "SPT " + v).ToList();

        string? waiting = null;
        foreach (var spt in newer.Where(v => SameStart(v, now.Spt, 2)))
        {
            if (await FikaForAsync(spt, now.Fika, big, ct) is not { } fika) waiting ??= $"SPT {spt} waits for a Fika that supports it.";
            else if (await files.FileAsync(spt, ct) is not { } file) waiting ??= $"SPT {spt} waits for its download.";
            else return new PairNews(new TestedPair(spt, await images.DigestAsync(spt, ct), fika, file), waiting, big);
        }
        return await FikaForAsync(now.Spt, now.Fika, big, ct) is { } newFika && Order.Compare(newFika, now.Fika) > 0
            ? new PairNews(now with { Fika = newFika }, waiting, big)
            : new PairNews(null, waiting, big);
    }

    // Both of Fika's mods must have it. Never older than now, because players' settings would not go back.
    private async Task<string?> FikaForAsync(string spt, string now, List<string> big, CancellationToken ct)
    {
        var server = (await forge.GetModAsync(FikaMods.Server, spt, null, ct)).Version?.Version;
        if (server is not null && !SameStart(server, now, 1) && Order.Compare(server, now) > 0)
        {
            var name = $"Fika {server}";
            if (!big.Contains(name)) big.Add(name);
            server = now; // The one there is may do for this SPT as well.
        }
        if (server is null || server.Contains('-') || Order.Compare(server, now) < 0) return null;
        foreach (var part in new[] { FikaMods.Server, FikaMods.Client })
            if ((await forge.GetModAsync(part, spt, server, ct)).Version is null) return null;
        return server;
    }

    private static bool SameStart(string a, string b, int count) => a.Split('.').Take(count).SequenceEqual(b.Split('.').Take(count));
}
