using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using Manager.Core.Files;
using Manager.Core.Mods;
using Manager.Core.Players;
using Manager.Core.Server;

namespace Manager.Core.Headless;

/// <summary>Fika's settings for all headless clients. They count from the next start of SPT.</summary>
/// <param name="RaidsBeforeRestart">After how many raids a client starts its game again.</param>
/// <param name="LevelFollowsPlayers">Whether a client's level is the average of the players in its raid.</param>
public sealed record FikaWide(int RaidsBeforeRestart, bool LevelFollowsPlayers);

public interface IFikaHeadless
{
    /// <summary>The profiles of the connected clients, with the number of players in each one's raid, which counts the host. Null if not known.</summary>
    Task<IReadOnlyDictionary<string, int>?> ConnectedAsync(CancellationToken ct);

    /// <summary>A profile for a new client: one that nobody uses, or else a new one, for which SPT must run.</summary>
    Task<string> ProfileAsync(IReadOnlySet<string> used, CancellationToken ct);

    /// <summary>Sets or takes away the name that players see. It counts from the next start of SPT.</summary>
    void Name(string profileId, string? name);

    /// <summary>Null if Fika's settings cannot be read.</summary>
    FikaWide? ReadWide();

    void WriteWide(FikaWide value);
}

/// <summary>Asks Fika about headless clients and changes its settings for them (Adapter).</summary>
public sealed class FikaHeadless(ManagerPaths paths, int port = SptAddress.Port) : IFikaHeadless, IDisposable
{
    private const int MostClients = 200;
    private const string Headless = "headless";

    private static readonly JsonSerializerOptions Indented = new() { WriteIndented = true, Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    private readonly FikaApi _api = new(paths, port);
    private readonly Lock _lock = new();

    public async Task<IReadOnlyDictionary<string, int>?> ConnectedAsync(CancellationToken ct)
    {
        try
        {
            if (_api.Key() is not { } key) return null;
            var connected = new Dictionary<string, int>();
            foreach (var client in FikaApi.Items(await _api.AskAsync(HttpMethod.Get, Headless, key, ct), "headlessClients").Take(MostClients))
            {
                var players = client["players"]?.GetValue<int>() ?? 0;
                if (client["profileId"]?.GetValue<string>() is { } id && (client["state"]?.GetValue<int>() == 0 || players > 0)) connected[id] = players;
            }
            return connected;
        }
        catch (Exception e) when (FikaApi.IsTrouble(e, ct))
        {
            return null;
        }
    }

    public async Task<string> ProfileAsync(IReadOnlySet<string> used, CancellationToken ct)
    {
        const string wait = "Fika could not give the client a profile. SPT must be running with Fika for that.";
        var connected = await ConnectedAsync(ct) ?? throw new HeadlessRefusedException(wait);
        if (Profiles().FirstOrDefault(id => !used.Contains(id) && !connected.ContainsKey(id)) is { } free) return free;
        try
        {
            var answer = await _api.AskAsync(HttpMethod.Post, "createheadlessprofile", _api.Key()!, ct);
            var id = answer is JsonObject fields ? fields.FirstOrDefault(f => f.Key.Equals("id", StringComparison.OrdinalIgnoreCase)).Value : answer;
            return id?.GetValue<string>() is { } made && IsId(made) ? made : throw new HeadlessRefusedException("Fika's answer about the new profile is not usable.");
        }
        catch (Exception e) when (FikaApi.IsTrouble(e, ct))
        {
            throw new HeadlessRefusedException($"{wait} ({e.Message})");
        }
    }

    public void Name(string profileId, string? name)
    {
        lock (_lock)
        {
            var names = Settings()[Headless]?["profiles"]?["aliases"] as JsonObject ?? [];
            if (name is null ? !names.Remove(profileId) : names[profileId]?.ToString() == name) return;
            if (name is not null) names[profileId] = name;
            Write([Headless, "profiles", "aliases"], names.Count == 0 ? "{}" : names.ToJsonString(Indented));
        }
    }

    public FikaWide? ReadWide()
    {
        try
        {
            return _api.Settings()?[Headless] is JsonObject wide
                ? new FikaWide(wide["restartAfterAmountOfRaids"]?.GetValue<int>() ?? 1, wide["setLevelToAverageOfLobby"]?.GetValue<bool>() ?? true) : null;
        }
        catch (Exception e) when (FikaApi.IsTrouble(e, default))
        {
            return null;
        }
    }

    public void WriteWide(FikaWide value)
    {
        if (value.RaidsBeforeRestart is < 1 or > 20) throw new HeadlessRefusedException("A client can start again after 1 to 20 raids.");
        lock (_lock)
        {
            Settings();
            Write([Headless, "restartAfterAmountOfRaids"], $"{value.RaidsBeforeRestart}");
            Write([Headless, "setLevelToAverageOfLobby"], value.LevelFollowsPlayers ? "true" : "false");
        }
    }

    public void Dispose() => _api.Dispose();

    private JsonObject Settings() => _api.Settings() as JsonObject
        ?? throw new HeadlessRefusedException("Fika's settings (fika.jsonc) cannot be read. Is Fika installed?");

    private void Write(string[] path, string value)
    {
        var file = _api.SettingsFile!;
        var old = File.ReadAllBytes(file);
        try
        {
            var text = JsonText.With(EditableText.Decode(old), path, value);
            ConfigFiles.Replace(file, [.. old.AsSpan().StartsWith(EditableText.Mark) ? EditableText.Mark : [], .. EditableText.Encode(text)]);
        }
        catch (Exception e) when (e is FileRefusedException or JsonException)
        {
            throw new HeadlessRefusedException("Fika's settings (fika.jsonc) cannot be changed. " + e.Message);
        }
    }

    /// <summary>The profiles that Fika made for headless clients.</summary>
    private IEnumerable<string> Profiles()
    {
        if (LinkSafeFiles.IsLink(paths.Profiles) || !Directory.Exists(paths.Profiles)) yield break;
        foreach (var file in Directory.EnumerateFiles(paths.Profiles, "*.json").Order(StringComparer.Ordinal))
            if (Path.GetFileNameWithoutExtension(file) is var id && IsId(id) && IsHeadless(file)) yield return id;
    }

    private static bool IsHeadless(string file)
    {
        try
        {
            return ConfigFiles.Read(file, out var json) == FileState.Read
                && json?["info"]?["username"]?.GetValue<string>().StartsWith(ProfileFiles.HeadlessPrefix, StringComparison.Ordinal) == true;
        }
        catch (Exception e) when (FikaApi.IsTrouble(e, default))
        {
            return false;
        }
    }

    private static bool IsId(string id) => id.Length == 24 && id.All(char.IsAsciiHexDigitLower);
}
