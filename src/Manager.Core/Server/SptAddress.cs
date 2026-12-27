using System.Net.Security;

namespace Manager.Core.Server;

/// <summary>Where SPT answers on this machine.</summary>
internal static class SptAddress
{
    public const int Port = 6969;

    public static HttpClient CreateClient(int port, int? longestAnswer = null)
    {
        var handler = new SocketsHttpHandler
        {
            // SPT makes its own certificate, so none can be checked. That is only safe because this client
            // calls this one address: no redirects and no proxy.
            SslOptions = new SslClientAuthenticationOptions { RemoteCertificateValidationCallback = (_, _, _, _) => true },
            AllowAutoRedirect = false,
            UseProxy = false,
        };
        var client = new HttpClient(handler)
        {
            BaseAddress = new Uri($"https://localhost:{port}/"),
            Timeout = TimeSpan.FromSeconds(5),
        };
        if (longestAnswer is { } limit) client.MaxResponseContentBufferSize = limit;
        return client;
    }
}
