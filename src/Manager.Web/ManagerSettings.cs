using Manager.Core.Forge;
using Manager.Core.Install;
using Manager.Core.Server;
using Manager.Core.Updates;

namespace Manager.Web;

/// <summary>A setting is missing or wrong, so the manager cannot start. The message is shown to the user.</summary>
public sealed class SettingsException(string message) : Exception(message);

/// <summary>What the environment variables say, and without Docker also what was chosen at setup.</summary>
internal sealed class ManagerSettings
{
    private const string ExamplePassword = "change-me";

    public required IAdminPassword Password { get; init; }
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

    /// <summary>The SPT that the manager was tested with.</summary>
    public required string TestedSpt { get; init; }

    /// <summary>The version that the manager's own SPT can be updated to, or null.</summary>
    public string? NewerSpt => OwnsSpt && ModVersionOrder.Instance.Compare(SptVersion, TestedSpt) < 0 ? TestedSpt : null;

    /// <summary>The version the user holds Fika at, or null.</summary>
    public string? FikaPin { get; init; }

    /// <summary>What Fika is brought to at the start.</summary>
    public string FikaVersion => FikaPin ?? TestedFika;
    public string? BackendIp { get; init; }

    /// <summary>The page's port.</summary>
    public int Port { get; init; } = 8080;

    /// <summary>The version without Docker, or null.</summary>
    public StandaloneHome? Standalone { get; init; }

    /// <summary>Whether SPT is one that the manager set up without Docker, and so replaces itself.</summary>
    public bool OwnsSpt { get; init; }

    public static ManagerSettings Read(IConfiguration values)
    {
        var home = values[StandaloneHome.Setting] is { Length: > 0 } root ? new StandaloneHome(root) : null;
        var saved = home is null ? null : new SettingsFile(home.Data).Load() ?? throw new SettingsException("The manager is not set up yet.");

        var password = values["MANAGER_PASSWORD"];
        if (string.IsNullOrWhiteSpace(password) || password == ExamplePassword)
            password = saved is null ? throw new SettingsException("Set MANAGER_PASSWORD in compose.yaml.") : null;

        var sptDir = saved?.SptDir ?? Or("SPT_DIR", "/opt/spt");
        return new ManagerSettings
        {
            Password = password is null ? new HashedPassword(saved!.PasswordHash) : new PlainPassword(password),
            SptDir = sptDir,
            DataDir = home?.Data ?? Or("DATA_DIR", "/data"),
            PristineConfigs = home is null ? Or("PRISTINE_CONFIGS", "/opt/manager/pristine-configs") : OriginalConfigs.Folder(home.Data),
            SptVersion = values["SPT_VERSION"] is { Length: > 0 } version ? version : SptVersions.Installed(sptDir)
                ?? throw new SettingsException($"SPT's version cannot be read from its files in {sptDir}. Check that folder, or set SPT_VERSION."),
            TestedSpt = Or("TESTED_SPT", TestedPair.Current.Spt),
            TestedFika = Or("TESTED_FIKA", TestedPair.Current.Fika),
            FikaPin = values["FIKA_VERSION"] is { Length: > 0 } pin ? pin.Trim() : null,
            BackendIp = saved?.PlayerAddress ?? values["SPT_BACKEND_IP"],
            UpdaterDir = values["UPDATER_DIR"] is { Length: > 0 } updater ? updater : null,
            ServedClientDir = values["SERVED_CLIENT_DIR"] is { Length: > 0 } served ? served : null,
            Port = saved?.Port ?? 8080,
            Standalone = home,
            OwnsSpt = saved?.OwnsSpt == true,
        };

        string Or(string name, string otherwise) => values[name] is { Length: > 0 } value ? value : otherwise;
    }
}
