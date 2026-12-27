namespace Manager.Core.Server;

/// <summary>Calls SPT's health address on this machine.</summary>
public sealed class SptHealthProbe(int port = SptAddress.Port) : IHealthProbe, IDisposable
{
    private readonly HttpClient _http = SptAddress.CreateClient(port);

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
