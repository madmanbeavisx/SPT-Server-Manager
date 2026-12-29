using System.Text.Json;
using Manager.Core.Server;

namespace Manager.Web;

/// <param name="PlayerAddress">What players put in their launcher.</param>
/// <param name="Port">Of the manager's page.</param>
/// <param name="OwnsSpt">Whether the manager set this SPT up, and so may replace it with a newer one.</param>
internal sealed record StandaloneSettings(string PasswordHash, string PlayerAddress, int Port, string SptDir, bool OwnsSpt);

/// <summary>What was chosen on the setup page (Repository).</summary>
internal sealed class SettingsFile(string dataDir)
{
    private const UnixFileMode OwnerOnly = UnixFileMode.UserRead | UnixFileMode.UserWrite;

    private static readonly JsonSerializerOptions Format = new(JsonSerializerDefaults.Web)
    {
        RespectNullableAnnotations = true, RespectRequiredConstructorParameters = true, WriteIndented = true,
    };

    private string FileName => Path.Combine(dataDir, "settings.json");

    /// <summary>Null before setup is finished.</summary>
    public StandaloneSettings? Load()
    {
        try
        {
            if (!File.Exists(FileName)) return null;
            var saved = JsonSerializer.Deserialize<StandaloneSettings>(File.ReadAllBytes(FileName), Format);
            if (saved is { Port: > 0 and <= 65535, SptDir.Length: > 0 }) return saved;
        }
        catch (Exception e) when (e is JsonException or IOException or UnauthorizedAccessException)
        {
        }
        throw new SettingsException($"{FileName} cannot be read. Repair it, or delete it to set the manager up again. Profiles and mods are kept.");
    }

    public void Save(StandaloneSettings settings)
    {
        PrivateFolder.Create(dataDir);
        ConfigFiles.Replace(FileName, JsonSerializer.SerializeToUtf8Bytes(settings, Format), OwnerOnly);
    }
}
