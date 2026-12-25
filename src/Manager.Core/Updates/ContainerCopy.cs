using System.Text.Json.Nodes;

namespace Manager.Core.Updates;

/// <summary>Describes a new container that is set up like an existing one, but made from another image.</summary>
internal static class ContainerCopy
{
    private const string ComposeLabels = "com.docker.compose.";
    private const string ComposeImage = ComposeLabels + "image";

    /// <param name="container">What Docker says about the container.</param>
    /// <param name="oldImage">What it says about the image the container was made from.</param>
    /// <param name="newId">The new image's ID as Compose writes it down.</param>
    /// <returns>What Docker needs to make it, and the networks to connect it to afterwards.</returns>
    public static (JsonObject Container, IReadOnlyList<(string Name, JsonObject Endpoint)> MoreNetworks) Make(
        JsonObject container, JsonObject oldImage, string newId)
    {
        var made = (JsonObject)container["Config"]!.DeepClone();
        var defaults = oldImage["Config"] as JsonObject ?? [];
        // Docker mixes the image's own settings into the container's. Those must come from the new image.
        foreach (var (key, value) in defaults) Subtract(made, key, value);

        var id = container["Id"]!.GetValue<string>();
        if (made["Hostname"]?.GetValue<string>() is { Length: > 0 } host && id.StartsWith(host, StringComparison.Ordinal)) made.Remove("Hostname");
        // Compose looks at this to see whether the container is up to date.
        if (made["Labels"] is JsonObject labels && labels.ContainsKey(ComposeImage)) labels[ComposeImage] = newId;

        made["HostConfig"] = container["HostConfig"]!.DeepClone();
        var networks = (container["NetworkSettings"]?["Networks"] as JsonObject ?? [])
            .Select(network => (network.Key, Endpoint(network.Value as JsonObject ?? [], id))).ToList();
        // Older versions of Docker take only one here.
        if (networks.Count > 0) made["NetworkingConfig"] = new JsonObject { ["EndpointsConfig"] = new JsonObject { [networks[0].Key] = networks[0].Item2 } };
        return (made, networks.Skip(1).ToList());
    }

    private static void Subtract(JsonObject made, string key, JsonNode? value)
    {
        switch (made[key], value)
        {
            case (JsonArray own, JsonArray given) when key == "Env":
                var names = given.Select(entry => entry!.GetValue<string>()).ToHashSet();
                made[key] = new JsonArray(own.Where(entry => !names.Contains(entry!.GetValue<string>())).Select(entry => entry!.DeepClone()).ToArray());
                break;
            case (JsonObject own, JsonObject given) when key is "Labels" or "ExposedPorts" or "Volumes":
                // An image that Compose built has its labels too, but the container's own ones are how Compose finds it.
                foreach (var (name, entry) in given)
                    if (!name.StartsWith(ComposeLabels, StringComparison.Ordinal) && own.ContainsKey(name) && JsonNode.DeepEquals(own[name], entry)) own.Remove(name);
                break;
            case ({ } own, _) when key != "Image" && JsonNode.DeepEquals(own, value):
                made.Remove(key);
                break;
        }
    }

    // Only what was asked for. The addresses it had are given out anew.
    private static JsonObject Endpoint(JsonObject network, string id)
    {
        var endpoint = new JsonObject();
        foreach (var key in new[] { "IPAMConfig", "Links", "DriverOpts" })
            if (network[key] is { } value) endpoint[key] = value.DeepClone();
        if (network["Aliases"] is JsonArray aliases)
            endpoint["Aliases"] = new JsonArray(aliases.Where(alias => !id.StartsWith(alias!.GetValue<string>(), StringComparison.Ordinal))
                .Select(alias => alias!.DeepClone()).ToArray());
        return endpoint;
    }
}
