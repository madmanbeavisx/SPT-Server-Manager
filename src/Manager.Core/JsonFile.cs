using System.Text.Json;
using System.Text.Json.Serialization;
using Manager.Core.Server;

namespace Manager.Core;

/// <summary>Keeps one record as a JSON file in the data folder (Repository).</summary>
/// <param name="name">What the file is, for the user.</param>
public class JsonFile<T>(string path, string name, T missing) where T : class
{
    private static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true,
        RespectNullableAnnotations = true,
        RespectRequiredConstructorParameters = true,
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase) },
    };

    /// <summary>Throws an <see cref="InvalidDataException"/> if the file cannot be read.</summary>
    public T Load()
    {
        try
        {
            return JsonSerializer.Deserialize<T>(File.ReadAllBytes(path), Options) ?? throw new JsonException();
        }
        catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException)
        {
            return missing;
        }
        catch (Exception e) when (e is JsonException or IOException or UnauthorizedAccessException)
        {
            throw new InvalidDataException($"{name} ({Path.GetFileName(path)}) cannot be read.", e);
        }
    }

    public void Save(T value)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        ConfigFiles.Replace(path, JsonSerializer.SerializeToUtf8Bytes(value, Options));
    }
}
