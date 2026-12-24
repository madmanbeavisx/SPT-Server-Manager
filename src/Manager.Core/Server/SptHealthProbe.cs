using System.Net.Security;

namespace Manager.Core.Server;

/// <summary>Calls SPT's health address on this machine.</summary>
public sealed class SptHealthProbe : IHealthProbe, IDisposable
{
    private readonly HttpClient _http;

    public SptHealthProbe(int port = 6969)
    {
        var handler = new SocketsHttpHandler
        {
            // SPT makes its own certificate, so none can be checked. That is only safe because this client
            // calls this one address: no redirects and no proxy.
            SslOptions = new SslClientAuthenticationOptions { RemoteCertificateValidationCallback = (_, _, _, _) => true },
            AllowAutoRedirect = false,
            UseProxy = false,
        };
        _http = new HttpClient(handler)
        {
            BaseAddress = new Uri($"https://localhost:{port}/"),
            Timeout = TimeSpan.FromSeconds(5),
        };
    }

    public async Task<bool> IsHealthyAsync(CancellationToken ct)
    {
        try
        {
            // Only the status counts. The rest is not read, because a mod could send without end.
            using var response = await _http.GetAsync("health", HttpCompletionOption.ResponseHeadersRead, ct);
            return response.IsSuccessStatusCode;
        }
        catch (Exception e) when (e is HttpRequestException or IOException || (e is OperationCanceledException && !ct.IsCancellationRequested))
        {
            return false;
        }
    }

    public void Dispose() => _http.Dispose();
}
