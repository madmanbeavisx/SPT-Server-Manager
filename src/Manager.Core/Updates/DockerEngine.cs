using System.Net;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Manager.Core.Updates;

/// <summary>Docker refused something, or an update cannot be made. The message is shown to the user.</summary>
public sealed class UpdateFailedException(string message) : Exception(message);

/// <summary>The few things that the updater needs from Docker.</summary>
public interface IDockerEngine
{
    /// <summary>All containers, also stopped ones, with this label.</summary>
    Task<IReadOnlyList<string>> ListAsync(string label, CancellationToken ct);

    /// <summary>What Docker knows about a container, or null if there is none with this name or ID.</summary>
    Task<JsonObject?> ContainerAsync(string id, CancellationToken ct);
    Task<JsonObject?> ImageAsync(string id, CancellationToken ct);

    /// <summary>The ID of the part for our platform, if the image has several. Compose writes this one down.</summary>
    Task<string?> PlatformIdAsync(string id, CancellationToken ct);
    Task PullAsync(string repository, string tag, CancellationToken ct);
    Task TagAsync(string image, string repository, string tag, CancellationToken ct);
    Task RemoveImageAsync(string image, CancellationToken ct);
    Task CreateAsync(string name, JsonObject container, CancellationToken ct);
    Task ConnectAsync(string network, string container, JsonObject endpoint, CancellationToken ct);
    Task StartAsync(string id, CancellationToken ct);
    Task StopAsync(string id, CancellationToken ct);
    Task RenameAsync(string id, string name, CancellationToken ct);
    Task RemoveAsync(string id, CancellationToken ct);
}

/// <summary>Docker's API on its socket.</summary>
public sealed class DockerEngine(HttpClient http) : IDockerEngine
{
    public const string Socket = "/var/run/docker.sock";
    private const string Platform = "linux/amd64"; // The only one that SPT's image has.
    private const string PlatformJson = """{"os":"linux","architecture":"amd64"}""";

    public static HttpClient CreateClient(string socket = Socket) => new(new SocketsHttpHandler
    {
        ConnectCallback = async (_, ct) =>
        {
            var connection = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
            try
            {
                await connection.ConnectAsync(new UnixDomainSocketEndPoint(socket), ct);
                return new NetworkStream(connection, ownsSocket: true);
            }
            catch
            {
                connection.Dispose();
                throw;
            }
        },
    }) { BaseAddress = new Uri("http://docker/"), Timeout = Timeout.InfiniteTimeSpan }; // Stopping SPT can take long.

    public async Task<IReadOnlyList<string>> ListAsync(string label, CancellationToken ct)
    {
        var filters = new JsonObject { ["label"] = new JsonArray(label) }.ToJsonString();
        var list = await GetAsync($"containers/json?all=true&filters={Uri.EscapeDataString(filters)}", ct);
        return list!.AsArray().Select(container => container!["Id"]!.GetValue<string>()).ToList();
    }

    public async Task<JsonObject?> ContainerAsync(string id, CancellationToken ct) =>
        (JsonObject?)await GetAsync($"containers/{Uri.EscapeDataString(id)}/json", ct);

    public async Task<JsonObject?> ImageAsync(string id, CancellationToken ct) => (JsonObject?)await GetAsync($"images/{id}/json", ct);

    // An older Docker does not know the question. It then gives the ID of the whole, as it does to Compose.
    public async Task<string?> PlatformIdAsync(string id, CancellationToken ct) =>
        (await GetAsync($"images/{id}/json?platform={Uri.EscapeDataString(PlatformJson)}", ct))?["Id"]?.GetValue<string>();

    public async Task PullAsync(string repository, string tag, CancellationToken ct)
    {
        var address = $"images/create?fromImage={Uri.EscapeDataString(repository)}&tag={Uri.EscapeDataString(tag)}&platform={Uri.EscapeDataString(Platform)}";
        using var request = new HttpRequestMessage(HttpMethod.Post, address);
        using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
        await CheckAsync(response, ct);
        // It answers at once, and then tells how it goes, one JSON object per line. Errors come there too.
        using var lines = new StreamReader(await response.Content.ReadAsStreamAsync(ct));
        while (await lines.ReadLineAsync(ct) is { } line)
            if (line.Length > 0 && JsonNode.Parse(line)?["error"]?.GetValue<string>() is { } error)
                throw new UpdateFailedException("The new version could not be downloaded: " + error);
    }

    public Task TagAsync(string image, string repository, string tag, CancellationToken ct) =>
        PostAsync($"images/{image}/tag?repo={Uri.EscapeDataString(repository)}&tag={Uri.EscapeDataString(tag)}", null, ct);

    public Task RemoveImageAsync(string image, CancellationToken ct) => SendAsync(HttpMethod.Delete, $"images/{image}", null, ct);

    public Task CreateAsync(string name, JsonObject container, CancellationToken ct) =>
        PostAsync($"containers/create?name={Uri.EscapeDataString(name)}&platform={Uri.EscapeDataString(Platform)}", container, ct);

    public Task ConnectAsync(string network, string container, JsonObject endpoint, CancellationToken ct) =>
        PostAsync($"networks/{Uri.EscapeDataString(network)}/connect",
            new JsonObject { ["Container"] = container, ["EndpointConfig"] = endpoint.DeepClone() }, ct);

    public Task StartAsync(string id, CancellationToken ct) => PostAsync($"containers/{id}/start", null, ct);

    /// <summary>Docker waits as long as compose.yaml says, so that SPT can save.</summary>
    public Task StopAsync(string id, CancellationToken ct) => PostAsync($"containers/{id}/stop", null, ct);

    public Task RenameAsync(string id, string name, CancellationToken ct) =>
        PostAsync($"containers/{id}/rename?name={Uri.EscapeDataString(name)}", null, ct);

    /// <summary>Its volumes stay.</summary>
    public Task RemoveAsync(string id, CancellationToken ct) => SendAsync(HttpMethod.Delete, $"containers/{id}?force=true", null, ct);

    private async Task<JsonNode?> GetAsync(string address, CancellationToken ct)
    {
        using var response = await http.GetAsync(address, ct);
        if (response.StatusCode == HttpStatusCode.NotFound) return null;
        await CheckAsync(response, ct);
        return await response.Content.ReadFromJsonAsync<JsonNode>(ct);
    }

    private Task PostAsync(string address, JsonObject? body, CancellationToken ct) => SendAsync(HttpMethod.Post, address, body, ct);

    private async Task SendAsync(HttpMethod method, string address, JsonObject? body, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(method, address);
        // As a text with a length. Docker does not take a body in pieces everywhere.
        if (body is not null) request.Content = new StringContent(body.ToJsonString(), null, "application/json");
        using var response = await http.SendAsync(request, ct);
        await CheckAsync(response, ct);
    }

    private static async Task CheckAsync(HttpResponseMessage response, CancellationToken ct)
    {
        // 304: it was started or stopped already.
        if (response.IsSuccessStatusCode || response.StatusCode == HttpStatusCode.NotModified) return;
        var text = await response.Content.ReadAsStringAsync(ct);
        try
        {
            text = JsonNode.Parse(text)?["message"]?.GetValue<string>() ?? text;
        }
        catch (JsonException)
        {
        }
        throw new UpdateFailedException($"Docker says: {text.Trim()}");
    }
}
