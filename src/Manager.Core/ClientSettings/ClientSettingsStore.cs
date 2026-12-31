using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Manager.Core.Archives;
using Manager.Core.Files;
using Manager.Core.Server;
using ServerSettings.Shared;
using static Manager.Core.Mods.LinkSafeFiles;

namespace Manager.Core.ClientSettings;

/// <summary>
/// Keeps the settings files for players and what is chosen about them, apart from the installed mods (Repository).
/// Each file remembers what it was before its last change (Memento).
/// </summary>
public sealed class ClientSettingsStore(ManagerPaths paths)
{
    private static readonly JsonSerializerOptions Json = new()
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() },
        RespectNullableAnnotations = true,
        RespectRequiredConstructorParameters = true,
    };

    private readonly Lock _lock = new();

    private sealed record Saved(bool Send, IReadOnlyList<SettingChoice> Choices);

    /// <param name="After">The version that this was replaced by.</param>
    private sealed record Before(string After, string Text, Saved Saved);

    /// <summary>Who this server is for the players' games, and the last round it gave out.</summary>
    private sealed record Rounds(string Server, int Last);

    private string RoundsFile => Path.Combine(paths.ClientSettings, "rounds.json");
    private string ChoicesFile => Path.Combine(paths.ClientSettings, "choices.json");
    private string Texts => Path.Combine(paths.ClientSettings, "files");

    public IReadOnlyList<ClientFileState> All()
    {
        lock (_lock)
            return Load().Select(file => Describe(file.Key, ReadText(file.Key), file.Value))
                .OrderBy(file => file.Path, StringComparer.OrdinalIgnoreCase).ToList();
    }

    /// <summary>Tells this server apart from others that a player may use.</summary>
    public string Server
    {
        get
        {
            lock (_lock) return LoadRounds().Server;
        }
    }

    public ClientFileState Read(string path)
    {
        lock (_lock) return Find(Load(), path);
    }

    /// <summary>Takes an uploaded file. What was chosen about an earlier one stays.</summary>
    public ClientFileState Put(string path, string text)
    {
        path = UploadRules.Check(path);
        CheckSize(text);
        lock (_lock)
        {
            var all = Load();
            var old = all.ContainsKey(path) ? Find(all, path) : null;
            var saved = old is null ? new Saved(false, []) : new Saved(old.Send, old.Choices);
            return Replace(all, old, old?.Path ?? path, text, saved);
        }
    }

    /// <param name="send">Whether a whole file is sent. Of no meaning for others.</param>
    public ClientFileState Save(string path, string version, string text, IReadOnlyList<SettingChoice> choices, bool send)
    {
        lock (_lock)
        {
            var all = Load();
            var old = Find(all, path, version);
            // Browsers only know \n. The file keeps the line ends it has.
            text = text.ReplaceLineEndings(old.Text.Contains("\r\n") ? "\r\n" : "\n");
            CheckSize(text);
            // Some mods use their own kind of JSON, which is then "broken" from the start.
            if (FileSyntax.Mistake(path, text) is { } mistake && FileSyntax.Mistake(path, old.Text) is null)
                throw new FileRefusedException(mistake + " Nothing was saved.");
            var kept = Merge(old, choices);
            CheckNames(kept);
            CheckValues(old, text, kept);
            return Replace(all, old, old.Path, text, new(send && IsWhole(old.Path, text), kept));
        }
    }

    /// <summary>Gives a starting value to all players one more time.</summary>
    public ClientFileState Again(string path, string version, string section, string key)
    {
        lock (_lock)
        {
            var all = Load();
            var old = Find(all, path, version);
            if (old.Choices.FirstOrDefault(c => c.Section == section && c.Key == key) is not { Choice: Choice.Start } choice)
                throw new FileRefusedException("This setting has no starting value.");
            var round = NextRound();
            return Replace(all, old, old.Path, old.Text,
                new(old.Send, [.. old.Choices.Select(c => c == choice ? c with { Round = round } : c)]));
        }
    }

    /// <summary>Puts back what was there before the last change. Doing it again takes that back.</summary>
    public ClientFileState Undo(string path, string version)
    {
        lock (_lock)
        {
            var all = Load();
            var old = Find(all, path, version);
            if (Previous(old.Path, version) is not { } before) throw new FileRefusedException("There is no earlier version of this file.");
            return Replace(all, old, old.Path, before.Text, before.Saved);
        }
    }

    public void Remove(string path, string version)
    {
        lock (_lock)
        {
            var all = Load();
            var old = Find(all, path, version);
            all.Remove(old.Path);
            // First, so that a cut-off leaves a file that nothing knows, and not a file that is missing.
            SaveAll(all);
            Delete(FileOf(old.Path));
            Delete(UndoFile(old.Path));
            PruneEmpty(Texts, old.Path.Split('/'));
        }
    }

    // ---- What is allowed ----

    /// <summary>
    /// The choices as wanted, but with the rounds that are known here. A setting that was chosen once keeps its round, so
    /// that nobody gets a starting value again by accident.
    /// </summary>
    private List<SettingChoice> Merge(ClientFileState old, IReadOnlyList<SettingChoice> wanted)
    {
        var known = old.Choices.ToDictionary(c => (c.Section, c.Key));
        var merged = known.ToDictionary(c => c.Key, c => c.Value with { Choice = Choice.Own });
        int? next = null;
        foreach (var choice in wanted)
        {
            var key = (choice.Section, choice.Key);
            if (known.TryGetValue(key, out var before)) merged[key] = choice with { Round = before.Round };
            else if (choice.Choice != Choice.Own) merged[key] = choice with { Round = next ??= NextRound() };
        }
        return [.. merged.Values];
    }

    private static void CheckNames(IReadOnlyList<SettingChoice> choices)
    {
        if (choices.FirstOrDefault(c => c.Choice != Choice.Own && !(CfgText.IsName(c.Section) && CfgText.IsName(c.Key))) is { } wrong)
            throw new FileRefusedException($"{wrong.Section}, \"{wrong.Key}\": Mods cannot have a setting or section with this name, so it cannot be sent. Nothing was saved.");
    }

    private static void CheckValues(ClientFileState old, string text, IReadOnlyList<SettingChoice> choices)
    {
        if (IsWhole(old.Path, text)) return;
        var before = new CfgText(old.Text).Entries.ToDictionary(e => (e.Section, e.Key), e => e.Value);
        var chosen = choices.Where(c => c.Choice != Choice.Own).Select(c => (c.Section, c.Key)).ToHashSet();
        foreach (var entry in new CfgText(text).Entries)
        {
            var key = (entry.Section, entry.Key);
            if (!chosen.Contains(key) && before.TryGetValue(key, out var value) && value == entry.Value) continue;
            if (SettingCheck.Mistake(entry, entry.Value) is { } mistake)
                throw new FileRefusedException($"{entry.Section}, \"{entry.Key}\": {mistake} Nothing was saved.");
        }
    }

    private static void CheckSize(string text)
    {
        if (EditableText.Encode(text).Length > EditableText.MaxBytes) throw EditableText.TooLarge();
    }

    private static bool IsWhole(string path, string text) =>
        !(path.StartsWith("BepInEx/config/") && path.EndsWith(".cfg", StringComparison.OrdinalIgnoreCase)
            && new CfgText(text).Entries.Count > 0);

    // ---- The files ----

    private ClientFileState Replace(Dictionary<string, Saved> all, ClientFileState? old, string path, string text, Saved saved)
    {
        var version = VersionOf(text, saved);
        if (old?.Version == version) return old;

        // First, so that a file is never changed without a way back.
        if (old is null) Delete(UndoFile(path));
        else Write(UndoFile(path), JsonSerializer.SerializeToUtf8Bytes(new Before(version, old.Text, new(old.Send, old.Choices)), Json));
        Write(FileOf(path), EditableText.Encode(text));
        all[path] = saved;
        SaveAll(all);
        return Describe(path, text, saved);
    }

    private ClientFileState Find(Dictionary<string, Saved> all, string path, string? version = null)
    {
        // The spelling that is known, as Windows does not look at the letter case.
        if (all.Keys.FirstOrDefault(p => p.Equals(path, StringComparison.OrdinalIgnoreCase)) is not { } known)
            throw new FileRefusedException("This file does not exist any more. Load the page again.");
        var file = Describe(known, ReadText(known), all[known]);
        return version is null || file.Version == version ? file : throw new FileChangedException();
    }

    private ClientFileState Describe(string path, string text, Saved saved)
    {
        var version = VersionOf(text, saved);
        var whole = IsWhole(path, text);
        return new(path, text, version, whole, whole && saved.Send, saved.Choices, Previous(path, version) is not null);
    }

    private static string VersionOf(string text, Saved saved) =>
        Convert.ToHexStringLower(SHA256.HashData([.. JsonSerializer.SerializeToUtf8Bytes(saved, Json), .. Encoding.UTF8.GetBytes(text)]));

    private string ReadText(string path)
    {
        var parts = path.Split('/');
        var file = FileOf(path);
        if (IsLink(paths.ClientSettings) || IsLink(Texts) || FirstLink(Texts, parts) >= 0 || IsSpecial(file) || !File.Exists(file))
            throw new InvalidDataException($"The settings file {path} is missing on the server.");
        return EditableText.Decode(File.ReadAllBytes(file));
    }

    /// <summary>What a file was before its last change, if that change is what is there now.</summary>
    private Before? Previous(string path, string version)
    {
        try
        {
            var file = UndoFile(path);
            return File.Exists(file) && JsonSerializer.Deserialize<Before>(File.ReadAllBytes(file), Json) is { } before
                && before.After == version ? before : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    // A damaged list must not read as an empty one: players would silently lose what the server decides.
    private Dictionary<string, Saved> Load()
    {
        var all = new Dictionary<string, Saved>(StringComparer.OrdinalIgnoreCase);
        if (!File.Exists(ChoicesFile)) return all;
        try
        {
            foreach (var (path, saved) in JsonSerializer.Deserialize<Dictionary<string, Saved>>(File.ReadAllBytes(ChoicesFile), Json)
                ?? throw new JsonException())
            {
                if (saved is null || saved.Choices.Contains(null!) || UploadRules.Check(path) != path) throw new JsonException();
                all.Add(path, saved);
            }
            return all;
        }
        catch (Exception e) when (e is JsonException or FileRefusedException or ArgumentException)
        {
            throw new InvalidDataException("The list of client mod settings (client-settings/choices.json) cannot be read.", e);
        }
    }

    /// <summary>
    /// Counts for all settings together and never goes back, also not with an undo or when a file is removed: players only
    /// take a starting value with a higher round than the one they had.
    /// </summary>
    private int NextRound()
    {
        var rounds = LoadRounds();
        Write(RoundsFile, JsonSerializer.SerializeToUtf8Bytes(rounds = rounds with { Last = rounds.Last + 1 }, Json));
        return rounds.Last;
    }

    private Rounds LoadRounds()
    {
        try
        {
            if (File.Exists(RoundsFile))
                return JsonSerializer.Deserialize<Rounds>(File.ReadAllBytes(RoundsFile), Json) ?? throw new JsonException();
        }
        catch (JsonException e)
        {
            throw new InvalidDataException("The count of starting values (client-settings/rounds.json) cannot be read.", e);
        }
        var rounds = new Rounds(Guid.NewGuid().ToString("N"), 0);
        Write(RoundsFile, JsonSerializer.SerializeToUtf8Bytes(rounds, Json));
        return rounds;
    }

    private void SaveAll(Dictionary<string, Saved> all) => Write(ChoicesFile, JsonSerializer.SerializeToUtf8Bytes(all, Json));

    /// <summary>Where the text of a file is.</summary>
    internal string FileOf(string path) => Join(Texts, ArchivePaths.Split(path));

    private string UndoFile(string path) =>
        Path.Combine(paths.ClientSettings, "undo", Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(path))) + ".json");

    private static void Write(string file, byte[] content)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        ConfigFiles.Replace(file, content);
    }
}
