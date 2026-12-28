using System.Net.Http.Headers;
using System.Text.Json;
using Manager.Core.Updates;

namespace Versions;

/// <summary>SPT's own image on GitHub's registry. Anyone may read it.</summary>
internal sealed class ContainerRegistry(HttpClient http) : ISptImages
{
    private const string Image = "sp-tushonka/server-csharp";

    public async Task<IReadOnlyList<string>> VersionsAsync(CancellationToken ct)
    {
        using var response = await SendAsync(HttpMethod.Get, "tags/list?n=10000", ct);
        using var answer = JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct));
        return answer.RootElement.GetProperty("tags").EnumerateArray().Select(tag => tag.GetString()!).ToList();
    }

    public async Task<string> DigestAsync(string version, CancellationToken ct)
    {
        using var response = await SendAsync(HttpMethod.Head, "manifests/" + version, ct);
        return response.Headers.GetValues("docker-content-digest").Single();
    }

    private async Task<HttpResponseMessage> SendAsync(HttpMethod method, string path, CancellationToken ct)
    {
        using var pass = JsonDocument.Parse(await http.GetStringAsync($"https://ghcr.io/token?scope=repository:{Image}:pull", ct));
        using var request = new HttpRequestMessage(method, $"https://ghcr.io/v2/{Image}/{path}");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", pass.RootElement.GetProperty("token").GetString());
        foreach (var type in new[] { "application/vnd.oci.image.index.v1+json", "application/vnd.oci.image.manifest.v1+json",
            "application/vnd.docker.distribution.manifest.list.v2+json", "application/vnd.docker.distribution.manifest.v2+json" })
            request.Headers.Accept.ParseAdd(type);
        var response = await http.SendAsync(request, ct);
        return response.EnsureSuccessStatusCode();
    }
}
