using System.Text.Json;

namespace Manager.Core.Mods;

/// <summary>Keeps the list of installed mods (Repository).</summary>
public interface IModStore
{
    IReadOnlyList<InstalledMod> Load();
    void Save(IReadOnlyList<InstalledMod> mods);
}

/// <summary>The list as a JSON file (Repository).</summary>
public class ModStore(ManagerPaths paths) : IModStore
{
    private const string Unreadable = "The list of installed mods (mods.json) cannot be read.";

    private static readonly JsonSerializerOptions Json = new()
    {
        WriteIndented = true,
        RespectNullableAnnotations = true,
        RespectRequiredConstructorParameters = true,
    };

    public IReadOnlyList<InstalledMod> Load()
    {
        try
        {
            var mods = JsonSerializer.Deserialize<List<InstalledMod>>(File.ReadAllBytes(paths.ModsJson), Json);
            // The serializer does not reject null items in a list.
            if (mods is null || mods.Any(m => m is null || m.ServerFiles.Contains(null!) || m.ClientFiles.Contains(null!)))
                throw new InvalidDataException(Unreadable);
            return mods;
        }
        catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException)
        {
            return [];
        }
        catch (Exception e) when (e is JsonException or IOException or UnauthorizedAccessException)
        {
            throw new InvalidDataException(Unreadable, e);
        }
    }

    public void Save(IReadOnlyList<InstalledMod> mods)
    {
        Directory.CreateDirectory(paths.DataDir);
        var temp = paths.ModsJson + ".tmp";
        using (var stream = File.Create(temp))
        {
            JsonSerializer.Serialize(stream, mods, Json);
            stream.Flush(flushToDisk: true);
        }
        File.Move(temp, paths.ModsJson, overwrite: true);
    }
}
