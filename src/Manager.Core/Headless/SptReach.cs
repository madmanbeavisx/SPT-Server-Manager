using System.Net;
using System.Net.Sockets;
using Manager.Core.Server;

namespace Manager.Core.Headless;

/// <summary>
/// Checks SPT's own address from this computer. SPT gives it to every game that connects, also to a headless client
/// beside it, and that one would then wait for ever.
/// </summary>
public sealed class SptReach(int port = SptAddress.Port, TimeSpan? limit = null)
{
    private readonly TimeSpan _limit = limit ?? TimeSpan.FromSeconds(5);

    /// <summary>Returns null, or what to tell the user.</summary>
    /// <param name="address">SPT's address as it was chosen, or null if it was not.</param>
    public async Task<string?> CheckAsync(string? address, CancellationToken ct)
    {
        if (string.IsNullOrEmpty(address) || address == "localhost" || IPAddress.TryParse(address, out var ip)
            && (IPAddress.IsLoopback(ip) || ip.Equals(IPAddress.Any) || ip.Equals(IPAddress.IPv6Any))) return null;

        using var time = CancellationTokenSource.CreateLinkedTokenSource(ct);
        time.CancelAfter(_limit);
        try
        {
            using var client = new TcpClient();
            await client.ConnectAsync(address, port, time.Token);
            return null;
        }
        catch (Exception e) when (e is SocketException or ArgumentException || e is OperationCanceledException && !ct.IsCancellationRequested)
        {
            return $"SPT tells every game to use the address {address}, but this computer cannot reach itself there on port {port}. "
                + "Many routers do not let a computer use its own public address. Use the address in your network, or turn on “NAT loopback” in the router.";
        }
    }
}
