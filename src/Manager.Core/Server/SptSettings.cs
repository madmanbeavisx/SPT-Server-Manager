using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using Manager.Core.Mods;

namespace Manager.Core.Server;

/// <summary>
/// The settings the manager insists on: where SPT listens and who may open its panel. They are set before
/// every start, because a new container has SPT's originals again.
/// </summary>
public class SptSettings(
    string configsDir, string originalsDir, string dataDir, string? backendIp, Action<string>? log = null)
    : IServerSettings
{
    private const string Characters = "ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789";
    private const int Length = 20;
    private const UnixFileMode OwnerOnly = UnixFileMode.UserRead | UnixFileMode.UserWrite;

    private readonly Lock _lock = new();

    private string PasswordFile => Path.Combine(dataDir, "panel-password");

    /// <summary>The password SPT's panel starts with. Made once and kept for the manager only.</summary>
    public string PanelStartPassword
    {
        get
        {
            lock (_lock)
            {
                if (File.Exists(PasswordFile))
                {
                    var saved = File.ReadAllText(PasswordFile);
                    if (saved.Length == Length && saved.All(Characters.Contains)) return saved;
                }
                var password = RandomNumberGenerator.GetString(Characters, Length);
                Directory.CreateDirectory(dataDir);
                ConfigFiles.Replace(PasswordFile, Encoding.ASCII.GetBytes(password), OwnerOnly);
                return password;
            }
        }
    }

    public void WriteHttpJson()
    {
        if (LinkSafeFiles.IsLink(configsDir))
            throw new InvalidDataException("SPT's configs folder is a link, so http.json was not written.");

        var path = Path.Combine(configsDir, "http.json");
        var http = ReadObject(path);
        var before = http?.DeepClone();
        if (http is null)
        {
            log?.Invoke("http.json is missing or unusable. It is made again from SPT's original.");
            http = ReadObject(Path.Combine(originalsDir, "http.json")) ?? throw new InvalidDataException(
                "SPT's http.json and its original are both unusable, so SPT was not started.");
        }

        http["ip"] = "0.0.0.0";
        http["port"] = 6969;
        http["backendIp"] = string.IsNullOrWhiteSpace(backendIp) ? "0.0.0.0" : backendIp;
        var authentication = Child(http, "webAuthenticationConfig");
        authentication["requireCredentialsOnLocalhost"] = true;
        Child(authentication, "defaultUser")["password"] = PanelStartPassword;

        if (before is null || !JsonNode.DeepEquals(before, http)) ConfigFiles.Write(path, http);
    }

    void IServerSettings.Apply() => WriteHttpJson();

    void IServerSettings.Capture() { }

    /// <summary>The object in a JSON file, or null if the file cannot be used.</summary>
    private static JsonObject? ReadObject(string path)
    {
        try
        {
            return ConfigFiles.Read(path, out var json) == FileState.Read ? json as JsonObject : null;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private static JsonObject Child(JsonObject parent, string name)
    {
        if (parent[name] is JsonObject child) return child;
        parent[name] = child = [];
        return child;
    }
}
