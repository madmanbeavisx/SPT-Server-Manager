using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Manager.Core.Players;

/// <summary>What a player has done as a PMC.</summary>
/// <param name="Id">The ID of the SPT profile.</param>
/// <param name="Name">The name in the game, which may differ from the one to sign in with.</param>
public sealed record PlayerRecord(string Id, string Name, int Prestige, int Level, long Experience, int Raids, int Survived, int Kills);

public interface IPlayerRecords
{
    /// <summary>All players with a character. Headless clients are not among them.</summary>
    IReadOnlyList<PlayerRecord> All();
}

/// <summary>
/// Reads the records from SPT's profiles. Those are large, so each is only read again once it has changed. While one
/// cannot be read, such as when SPT writes it, what was last known counts.
/// </summary>
public sealed class PlayerRecords(ManagerPaths paths) : IPlayerRecords
{
    private static readonly JsonSerializerOptions Options = new() { ReadCommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true };

    private readonly ConcurrentDictionary<string, (DateTime Written, PlayerRecord? Record)> _known = new();

    public IReadOnlyList<PlayerRecord> All() => ProfileFiles.In(paths).Select(profile => Read(profile.Id, profile.File)).OfType<PlayerRecord>().ToList();

    private PlayerRecord? Read(string id, string file)
    {
        var old = _known.TryGetValue(file, out var known) ? known.Record : null;
        try
        {
            var written = File.GetLastWriteTimeUtc(file);
            if (known.Written == written) return old;
            using var stream = ProfileFiles.Open(file);
            if (stream is null) return null;
            var record = Translate(id, JsonSerializer.Deserialize<Profile>(stream, Options));
            _known[file] = (written, record);
            return record;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException)
        {
            return old;
        }
    }

    private static PlayerRecord? Translate(string id, Profile? profile)
    {
        if (profile?.Characters?.Pmc is not { Info: { Nickname: { Length: > 0 } name } info } pmc
            || profile.Info?.Username?.StartsWith(ProfileFiles.HeadlessPrefix, StringComparison.Ordinal) == true) return null;
        var counters = pmc.Stats?.Eft?.OverallCounters?.Items ?? [];
        return new PlayerRecord(id, name, info.PrestigeLevel, info.Level, info.Experience, Count("Sessions", "Pmc"), Count("ExitStatus", "Survived", "Pmc"), Count("Kills"));

        int Count(params string[] key) => (int)Math.Clamp(counters.FirstOrDefault(counter => counter.Key?.SequenceEqual(key) == true)?.Value ?? 0, 0, int.MaxValue);
    }

    // The few parts of a profile that count here. The rest is skipped while reading.
    private sealed record Profile([property: JsonPropertyName("info")] Account? Info, [property: JsonPropertyName("characters")] Characters? Characters);
    private sealed record Account([property: JsonPropertyName("username")] string? Username);
    private sealed record Characters([property: JsonPropertyName("pmc")] Character? Pmc);
    private sealed record Character(CharacterInfo? Info, Statistics? Stats);
    private sealed record CharacterInfo(string? Nickname, int Level, long Experience, int PrestigeLevel);
    private sealed record Statistics(Eft? Eft);
    private sealed record Eft(Counters? OverallCounters);
    private sealed record Counters(IReadOnlyList<Counter>? Items);
    private sealed record Counter(IReadOnlyList<string>? Key, double Value);
}
