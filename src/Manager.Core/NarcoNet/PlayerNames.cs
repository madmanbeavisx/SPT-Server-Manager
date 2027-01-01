using System.Collections.Concurrent;
using System.Text.Json;
using Manager.Core.Players;

namespace Manager.Core.NarcoNet;

/// <param name="Id">The ID of the SPT profile, which NarcoNet knows players by.</param>
public sealed record KnownPlayer(string Id, string Name);

/// <summary>The players with a profile on this server.</summary>
public interface IPlayerNames
{
    IReadOnlyList<KnownPlayer> All();
}

/// <summary>
/// Reads the names from SPT's profiles. Those are large and change often, so each is only read up to the name, and
/// again once it has changed. A profile that cannot be read is left out.
/// </summary>
public sealed class PlayerNames(ManagerPaths paths) : IPlayerNames
{
    private readonly ConcurrentDictionary<string, (DateTime Written, string? Name)> _known = new();

    public IReadOnlyList<KnownPlayer> All() => ProfileFiles.In(paths)
        .Select(profile => (profile.Id, Name: NameIn(profile.File)))
        .Where(player => player.Name is not null)
        .Select(player => new KnownPlayer(player.Id, player.Name!))
        .OrderBy(player => player.Name, StringComparer.OrdinalIgnoreCase).ThenBy(player => player.Id, StringComparer.Ordinal)
        .ToList();

    private string? NameIn(string file)
    {
        try
        {
            var written = File.GetLastWriteTimeUtc(file);
            if (_known.TryGetValue(file, out var known) && known.Written == written) return known.Name;
            using var stream = ProfileFiles.Open(file);
            if (stream is null) return null;
            var name = ReadName(stream);
            _known[file] = (written, name);
            return name;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException or InvalidOperationException)
        {
            return null;
        }
    }

    /// <summary>The value info.username, read piece by piece.</summary>
    private static string? ReadName(Stream stream)
    {
        var buffer = new byte[16 * 1024];
        var state = new JsonReaderState(new JsonReaderOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true });
        var (filled, inInfo, started) = (0, false, false);
        while (true)
        {
            var read = stream.Read(buffer, filled, buffer.Length - filled);
            filled += read;
            if (!started && filled >= 3 && buffer.AsSpan(0, 3).SequenceEqual("\uFEFF"u8)) buffer.AsSpan(0, 3).Fill((byte)' ');
            started = true;

            var json = new Utf8JsonReader(buffer.AsSpan(0, filled), isFinalBlock: read == 0, state);
            // Stops in front of a name whose value is not in the buffer yet.
            var (before, done) = (state, 0);
            while (json.Read())
            {
                if (json.TokenType == JsonTokenType.PropertyName && json.CurrentDepth is 1 or 2)
                {
                    if (json.CurrentDepth == 1) inInfo = json.ValueTextEquals("info"u8);
                    else if (inInfo && json.ValueTextEquals("username"u8))
                    {
                        if (json.Read()) return json.TokenType == JsonTokenType.String ? json.GetString() : null;
                        break;
                    }
                }
                (before, done) = (json.CurrentState, (int)json.BytesConsumed);
            }
            if (read == 0) return null;
            state = before;
            buffer.AsSpan(done, filled - done).CopyTo(buffer);
            filled -= done;
            if (filled == buffer.Length) Array.Resize(ref buffer, buffer.Length * 2);
        }
    }
}
