using System.Text.Json;
using Manager.Core.Server;

namespace Manager.Core.Mods;

/// <summary>A change that has begun, and the copy that undoes it.</summary>
internal sealed record PendingChange(string Backup, bool ClientOnly);

/// <summary>Remembers the running change in change.json, so that it can be undone after the manager was killed.</summary>
internal sealed class ChangeJournal(ManagerPaths paths)
{
    private static readonly JsonSerializerOptions Json = new()
    {
        RespectNullableAnnotations = true,
        RespectRequiredConstructorParameters = true,
    };

    public bool Exists => Path.Exists(paths.ChangeJson);

    /// <summary>On disk when this returns.</summary>
    public void Write(PendingChange change) =>
        ConfigFiles.Replace(paths.ChangeJson, JsonSerializer.SerializeToUtf8Bytes(change, Json));

    public PendingChange Read()
    {
        try
        {
            return JsonSerializer.Deserialize<PendingChange>(File.ReadAllBytes(paths.ChangeJson), Json)
                ?? throw new JsonException();
        }
        catch (JsonException e)
        {
            throw new InvalidDataException($"{paths.ChangeJson} cannot be read.", e);
        }
    }

    public void Clear()
    {
        try
        {
            File.Delete(paths.ChangeJson);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            throw new IOException($"change.json could not be deleted: {e.Message}", e);
        }
    }
}
