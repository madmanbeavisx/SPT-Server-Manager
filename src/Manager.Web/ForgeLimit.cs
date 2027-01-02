using Manager.Core.Forge;

namespace Manager.Web;

/// <summary>Limits how long a page waits for an answer. The Forge may ask to wait for minutes when it is busy.</summary>
internal static class ForgeLimit
{
    public static readonly TimeSpan Usual = TimeSpan.FromSeconds(20);

    public static async Task<T> RunAsync<T>(TimeSpan limit, TimeProvider time, CancellationToken ct, Func<CancellationToken, Task<T>> ask, string who = "The Forge")
    {
        using var clock = new CancellationTokenSource(limit, time);
        using var both = CancellationTokenSource.CreateLinkedTokenSource(ct, clock.Token);
        try
        {
            return await ask(both.Token);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new ForgeUnavailableException(who + " took too long to answer. Try again later.");
        }
    }
}
