using System.Text.Json;
using Manager.Core.Updates;

namespace Manager.Web;

/// <summary>A setting is missing or wrong, so the manager cannot start. The message is shown to the user.</summary>
public sealed class SettingsException(string message) : Exception(message);

/// <summary>What the container's environment variables say. A class and not a record, so that it never prints its password.</summary>
internal sealed class ManagerSettings
{
    private const string ExamplePassword = "change-me";

    public required string Password { get; init; }
    public required string SptDir { get; init; }
    public required string DataDir { get; init; }
    public required string PristineConfigs { get; init; }

    /// <summary>See <see cref="Manager.Core.ManagerPaths.ServedClient"/>. Only the container image sets it.</summary>
    public string? ServedClientDir { get; init; }

    /// <summary>What the manager and the updater share. Only the container image sets it.</summary>
    public string? UpdaterDir { get; init; }
    public required string SptVersion { get; init; }

    /// <summary>The Fika that this SPT was tested with.</summary>
    public required string TestedFika { get; init; }

    /// <summary>The version the user holds Fika at, or null.</summary>
    public string? FikaPin { get; init; }

    /// <summary>What Fika is brought to at the start.</summary>
    public string FikaVersion => FikaPin ?? TestedFika;
    public string? BackendIp { get; init; }

    public static ManagerSettings Read(IConfiguration values)
    {
        var password = values["MANAGER_PASSWORD"];
        if (string.IsNullOrWhiteSpace(password) || password == ExamplePassword)
            throw new SettingsException("Set MANAGER_PASSWORD in compose.yaml.");

        var sptDir = Or("SPT_DIR", "/opt/spt");
        return new ManagerSettings
        {
            Password = password,
            SptDir = sptDir,
            DataDir = Or("DATA_DIR", "/data"),
            PristineConfigs = Or("PRISTINE_CONFIGS", "/opt/manager/pristine-configs"),
            SptVersion = values["SPT_VERSION"] is { Length: > 0 } version ? version : InstalledSptVersion(sptDir),
            TestedFika = Or("TESTED_FIKA", TestedPair.Current.Fika),
            FikaPin = values["FIKA_VERSION"] is { Length: > 0 } pin ? pin.Trim() : null,
            BackendIp = values["SPT_BACKEND_IP"],
            UpdaterDir = values["UPDATER_DIR"] is { Length: > 0 } updater ? updater : null,
            ServedClientDir = values["SERVED_CLIENT_DIR"] is { Length: > 0 } served ? served : null,
        };

        string Or(string name, string otherwise) => values[name] is { Length: > 0 } value ? value : otherwise;
    }

    /// <summary>
    /// Read from the list of libraries that is built with SPT's server, for example "SPT.Server.Linux/5.0.0-RELEASE+6f2bddd".
    /// The Forge knows versions as "5.0.0".
    /// </summary>
    private static string InstalledSptVersion(string sptDir)
    {
        const string server = "SPT.Server.Linux";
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
            throw new SettingsException("SPT's version cannot be read from its files. Check SPT_DIR, or set SPT_VERSION.");
        }
    }
}
