using System.Text.Json;
using System.Text.Json.Serialization;
using Manager.Core.Server;

namespace Manager.Core.Headless;

/// <summary>Keeps the headless clients and what is chosen for all of them (Repository).</summary>
public sealed class HeadlessStore(ManagerPaths paths)
{
    private const string Unreadable = "The list of headless clients (headless.json) cannot be read.";

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true,
        RespectNullableAnnotations = true,
        RespectRequiredConstructorParameters = true,
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase) },
    };

    public HeadlessList Load()
    {
        try
        {
            var list = JsonSerializer.Deserialize<HeadlessList>(File.ReadAllBytes(paths.HeadlessJson), Json);
            // The serializer does not reject null items in a list.
            return list is null || list.Clients.Contains(null!) ? throw new InvalidDataException(Unreadable) : list;
        }
        catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException)
        {
            return HeadlessList.Empty;
        }
        catch (Exception e) when (e is JsonException or IOException or UnauthorizedAccessException)
        {
            throw new InvalidDataException(Unreadable, e);
        }
    }

    public void Save(HeadlessList list)
    {
        Directory.CreateDirectory(paths.DataDir);
        ConfigFiles.Replace(paths.HeadlessJson, JsonSerializer.SerializeToUtf8Bytes(list, Json));
    }
}
