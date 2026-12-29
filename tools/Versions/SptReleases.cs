using System.Net;
using System.Text.Json;
using Manager.Core.Updates;

namespace Versions;

/// <summary>SPT's releases on GitHub.</summary>
internal sealed class SptReleases(HttpClient http) : ISptFiles
{
    public async Task<SptFile?> FileAsync(string version, CancellationToken ct)
    {
        using var answer = await http.GetAsync($"https://api.github.com/repos/SP-Tushonka/build/releases/tags/{version}", ct);
        if (answer.StatusCode == HttpStatusCode.NotFound) return null;
        using var release = JsonDocument.Parse(await answer.EnsureSuccessStatusCode().Content.ReadAsStringAsync(ct));
        var files = release.RootElement.GetProperty("assets").EnumerateArray()
            .Where(file => file.GetProperty("name").GetString()!.EndsWith(".7z", StringComparison.OrdinalIgnoreCase)).ToList();
        if (files is not [var only] || only.GetProperty("digest").GetString()?.Split(':') is not ["sha256", var hash]) return null;
        return new SptFile(only.GetProperty("browser_download_url").GetString()!, only.GetProperty("size").GetInt64(), hash);
    }
}
