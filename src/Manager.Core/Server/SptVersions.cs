using System.Text.Json;

namespace Manager.Core.Server;

public static class SptVersions
{
    /// <summary>
    /// Read from the list of libraries that is built with SPT's server, for example "SPT.Server.Linux/5.0.0-RELEASE+6f2bddd".
    /// The Forge knows versions as "5.0.0". Null if it cannot be read.
    /// </summary>
    public static string? Installed(string sptDir) => Read(sptDir, "SPT.Server.Linux") ?? Read(sptDir, "SPT.Server");

    private static string? Read(string sptDir, string server)
    {
        try
        {
            using var file = JsonDocument.Parse(File.ReadAllBytes(Path.Combine(sptDir, server + ".deps.json")));
            var name = file.RootElement.GetProperty("libraries").EnumerateObject()
                .Select(library => library.Name)
                .First(library => library.StartsWith(server + "/", StringComparison.Ordinal));
            return Version.Parse(name[(server.Length + 1)..].Split('-', '+')[0]).ToString();
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException
            or KeyNotFoundException or InvalidOperationException or FormatException or ArgumentException)
        {
            return null;
        }
    }
}
