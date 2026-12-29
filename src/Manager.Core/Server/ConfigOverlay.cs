using System.Text.Json;
using System.Text.Json.Nodes;
using Manager.Core.Mods;

namespace Manager.Core.Server;

/// <summary>
/// Keeps settings changed in SPT's own web panel when the container is replaced. Only the values that differ
/// from the image's originals are saved, so a new SPT version's other defaults still apply.
/// </summary>
public class ConfigOverlay(string pristineDir, string liveDir, string savedFile, Action<string>? log = null)
    : IKeptSettings
{
    /// <summary>
    /// One changed value: where it is, what kind of value the original had there, and what it is now or that
    /// it is gone.
    /// </summary>
    private sealed record Change(string[] Path, string Was, JsonNode? Value = null, bool Removed = false);

    private readonly Lock _lock = new(); // SPT may end while a file is being saved.

    private const string Absent = "Absent";

    private static readonly JsonSerializerOptions Json = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        AllowDuplicateProperties = false,
        RespectNullableAnnotations = true,
    };

    /// <summary>
    /// Written once the saved settings are in place, and removed once they have been read back. While it is
    /// there, the live files hold settings that are not saved yet. It lists the files that could not be set.
    /// </summary>
    private string Marker => Path.Combine(liveDir, ".manager-applied");

    public void Apply()
    {
        lock (_lock) ApplyAll();
    }

    public void Capture()
    {
        lock (_lock) CaptureAll();
    }

    /// <summary>
    /// Saves the changes in one file now, because it was edited here. When SPT does not run, the next start would
    /// otherwise put the settings from before over it.
    /// </summary>
    public void Keep(string name)
    {
        lock (_lock)
        {
            var saved = Load();
            Capture(name, saved);
            Save(saved);
        }
    }

    private void ApplyAll()
    {
        if (!CanUseLiveFolder()) return;
        // Left by a run that was cut off.
        if (ConfigFiles.Exists(Marker)) CaptureAll();

        var saved = Load();
        var skipped = new List<string>();
        foreach (var name in Names())
        {
            try
            {
                Apply(name, saved.GetValueOrDefault(name) ?? []);
            }
            catch (Exception e)
            {
                skipped.Add(name);
                Log($"{name} could not be changed: {e.Message}");
            }
        }
        ConfigFiles.Replace(Marker, JsonSerializer.SerializeToUtf8Bytes(skipped));
    }

    private void CaptureAll()
    {
        if (!CanUseLiveFolder()) return;
        var skipped = SkippedFiles();
        var saved = Load();
        foreach (var name in Names().Except(skipped))
        {
            try
            {
                Capture(name, saved);
            }
            catch (Exception e)
            {
                Log($"{name} could not be read: {e.Message}");
            }
        }
        Save(saved);
        LinkSafeFiles.Delete(Marker); // Whatever a mod may have put under that name.
    }

    /// <summary>Puts the changes in one live file into <paramref name="saved"/>.</summary>
    private void Capture(string name, Dictionary<string, List<Change>> saved)
    {
        var state = ConfigFiles.Read(Path.Combine(liveDir, name), out var live);
        if (state == FileState.NotAFile) Log($"{name} is not a normal file, so it was left alone.");
        if (state == FileState.Broken) Log($"{name} is not valid JSON. The settings saved before are kept.");
        if (state != FileState.Read) return;

        var original = ReadOriginal(name);
        var changes = new List<Change>();
        Compare([], original, live, changes);
        // A change this SPT version has no place for is kept for another version.
        changes.AddRange((saved.GetValueOrDefault(name) ?? []).Where(old =>
            !Fits(original, old) && !changes.Any(now => Overlap(now, old))).ToList());

        if (changes.Count > 0) saved[name] = changes;
        else saved.Remove(name);
    }

    /// <summary>
    /// Puts the saved changes into one live file. A file SPT could not use is made again from the original.
    /// </summary>
    private void Apply(string name, List<Change> changes)
    {
        var path = Path.Combine(liveDir, name);
        var state = ConfigFiles.Read(path, out var live);
        var usable = state == FileState.Read;
        if (usable && changes.Count == 0) return;
        if (!usable)
        {
            var problem = state switch
            {
                FileState.Missing => "is missing",
                FileState.Broken => "is not valid JSON",
                _ => "is not a normal file",
            };
            Log($"{name} {problem}. It is made again from SPT's original and the saved settings.");
        }

        var original = ReadOriginal(name);
        var result = (usable ? live : original)?.DeepClone();
        foreach (var change in changes)
        {
            if (Fits(original, change) && TryMake(result, change, out var changed)) result = changed;
            else Log($"A saved setting in {name} does not fit this SPT version: {string.Join('.', change.Path)}");
        }
        if (!usable || !JsonNode.DeepEquals(live, result)) ConfigFiles.Write(path, result);
    }

    private bool CanUseLiveFolder()
    {
        if (LinkSafeFiles.IsLink(liveDir))
        {
            Log("The configs folder is a link, so it was left alone.");
            return false;
        }
        return Directory.Exists(liveDir);
    }

    /// <summary>The image's config files. SPT's web address settings are set by <see cref="SptSettings"/>.</summary>
    public IEnumerable<string> Names() => NamesIn(pristineDir);

    internal static IEnumerable<string> NamesIn(string folder) => Directory.EnumerateFiles(folder, "*.json")
        .Select(file => Path.GetFileName(file))
        .Where(name => !name.Equals("http.json", StringComparison.OrdinalIgnoreCase))
        .Order(StringComparer.Ordinal);

    private JsonNode? ReadOriginal(string name) =>
        ConfigFiles.Read(Path.Combine(pristineDir, name), out var json) == FileState.Read
            ? json
            : throw new InvalidDataException($"SPT's original {name} cannot be read.");

    private static void Compare(string[] path, JsonNode? original, JsonNode? live, List<Change> changes)
    {
        if (original is JsonObject before && live is JsonObject after)
        {
            foreach (var (key, value) in after)
            {
                if (before.TryGetPropertyValue(key, out var old)) Compare([.. path, key], old, value, changes);
                else changes.Add(new Change([.. path, key], Absent, value?.DeepClone()));
            }
            foreach (var (key, value) in before)
                if (!after.ContainsKey(key))
                    changes.Add(new Change([.. path, key], Kind(value), Removed: true));
        }
        else if (!JsonNode.DeepEquals(original, live))
            changes.Add(new Change(path, Kind(original), live?.DeepClone()));
    }

    /// <summary>The kind of a value, with true and false as one.</summary>
    private static string Kind(JsonNode? node) => node?.GetValueKind() switch
    {
        null => nameof(JsonValueKind.Null),
        JsonValueKind.True or JsonValueKind.False => "Boolean",
        { } kind => kind.ToString(),
    };

    /// <summary>
    /// Whether this original still has what the change was made to: the same kind of value, or still none.
    /// </summary>
    private static bool Fits(JsonNode? original, Change change)
    {
        var node = original;
        var kind = Absent;
        var found = true;
        foreach (var key in change.Path)
            found = found && node is JsonObject parent && parent.TryGetPropertyValue(key, out node);
        if (found) kind = Kind(node);
        return kind == change.Was && TryMake(original?.DeepClone(), change, out _);
    }

    /// <summary>Makes a change, unless the objects leading to it are not there.</summary>
    private static bool TryMake(JsonNode? root, Change change, out JsonNode? result)
    {
        result = root;
        if (change.Path.Length == 0)
        {
            result = change.Value?.DeepClone();
            return true;
        }

        var node = root;
        foreach (var key in change.Path[..^1])
            if (node is not JsonObject parent || !parent.TryGetPropertyValue(key, out node))
                return false;
        if (node is not JsonObject holder) return false;

        if (change.Removed) holder.Remove(change.Path[^1]);
        else holder[change.Path[^1]] = change.Value?.DeepClone();
        return true;
    }

    private static bool Overlap(Change one, Change other) =>
        one.Path.Zip(other.Path).All(pair => pair.First == pair.Second);

    private string[] SkippedFiles()
    {
        try
        {
            return ConfigFiles.Read(Marker, out var json) == FileState.Read && json is JsonArray names
                ? names.Select(name => name?.ToString() ?? "").ToArray()
                : [];
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return [];
        }
    }

    /// <summary>
    /// The saved changes by file name. A broken file is set aside and reported; the live files then hold the
    /// only copy of the settings, and the next <see cref="Capture"/> saves them again.
    /// </summary>
    private Dictionary<string, List<Change>> Load()
    {
        if (!File.Exists(savedFile)) return [];
        try
        {
            var saved = JsonSerializer.Deserialize<Dictionary<string, List<Change>>>(File.ReadAllBytes(savedFile), Json);
            // The serializer does not reject null items in lists and arrays, or a missing value.
            if (saved is null || saved.Values.Any(changes =>
                    changes is null || changes.Any(c => c?.Path is null || c.Was is null || c.Path.Contains(null!))))
                throw new JsonException("Empty entry.");
            return saved;
        }
        catch (JsonException)
        {
            var aside = $"{savedFile}.broken-{Path.GetRandomFileName()}";
            File.Move(savedFile, aside);
            Log($"The saved settings cannot be read. They were moved to {Path.GetFileName(aside)}.");
            return [];
        }
    }

    private void Save(Dictionary<string, List<Change>> saved)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(savedFile))!);
        ConfigFiles.Replace(savedFile, JsonSerializer.SerializeToUtf8Bytes(saved, Json));
    }

    private void Log(string message) => log?.Invoke("SPT settings: " + message);
}
