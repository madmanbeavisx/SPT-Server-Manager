using Manager.Core.ClientSettings;
using Manager.Core.Files;
using Manager.Core.Mods;
using ServerSettings.Shared;

namespace Manager.Web;

/// <summary>A value typed for a setting.</summary>
internal sealed record SettingValue(string Section, string Key, string Value);

/// <summary>What is changed about a file.</summary>
/// <param name="Values">Are put into the text first.</param>
internal sealed record SettingsChange(string Text, IReadOnlyList<SettingValue> Values, IReadOnlyList<SettingChoice> Choices, bool Send);

internal sealed record SettingMistake(string Section, string Key, string Message);

internal sealed record SettingsPreview(string Text, IReadOnlyList<SettingMistake> Mistakes);

/// <param name="Added">The settings that the file did not have before.</param>
internal sealed record IncomingFile(string Path, bool IsNew, IReadOnlyList<string> Added, IReadOnlyList<string> Gone, string? Warning);

/// <summary>An upload that was looked at and waits for a yes.</summary>
internal sealed record IncomingSettings(Guid Id, IReadOnlyList<IncomingFile> Files);

/// <param name="Installed">Whether the manager has installed the mod.</param>
internal sealed record ClientFileRow(string Path, string Mod, bool Installed, bool Whole, int Must, int Start, bool Send);

/// <param name="NarcoNet">Whether it is installed.</param>
/// <param name="Warning">Why players would not get the settings, or null.</param>
internal sealed record ClientSettingsView(IReadOnlyList<ClientFileRow> Files, IReadOnlyList<string> Folders, bool NarcoNet, string? Warning);

/// <summary>Editing the settings of client mods for all players.</summary>
internal interface IClientSettingsEditing
{
    ClientSettingsView List();
    ClientFileState Read(string path);
    SettingsPreview Preview(string path, string text, IReadOnlyList<SettingValue> values);

    /// <param name="folder">Where a single file belongs. Not needed for .cfg files and archives.</param>
    /// <param name="addTo">An earlier upload that this one is added to, if it still waits.</param>
    Task<IncomingSettings> LookAsync(Stream file, string name, string? folder, Guid? addTo, CancellationToken ct);

    /// <summary>Takes the files of an upload. What went wrong afterwards is returned.</summary>
    Task<string?> TakeAsync(Guid id);

    Task<(ClientFileState File, string? Trouble)> SaveAsync(string path, string version, SettingsChange change);
    Task<(ClientFileState File, string? Trouble)> AgainAsync(string path, string version, string section, string key);
    Task<(ClientFileState File, string? Trouble)> UndoAsync(string path, string version);
    Task<string?> RemoveAsync(string path, string version);
}

/// <summary>Every change also makes the player pack and the files for sync mods again. SPT does not need to restart.</summary>
internal sealed class ClientSettingsEditing(
    ClientSettingsStore store, SettingsUpload uploads, UploadFolder folder, IModStore mods, IModsChanged changed, FileWrites writes,
    ISyncEditing sync) : IClientSettingsEditing
{
    private const string Config = "BepInEx/config";

    private readonly Lock _lock = new();
    private (Guid Id, IReadOnlyList<UploadedSettings> Files)? _waiting;

    public ClientSettingsView List()
    {
        var installed = mods.Load();
        var all = store.All();
        var files = all.Select(file =>
        {
            var (name, isInstalled) = ClientModNames.Of(file.Path, file.Text, installed);
            var chosen = SettingRules.Of([file]).Settings;
            return new ClientFileRow(file.Path, name, isInstalled, file.Whole,
                chosen.Count(rule => rule.Always), chosen.Count(rule => !rule.Always), file.Send);
        }).ToList();
        return new(files, ClientModNames.Folders(installed), sync.IsInstalled, Warning(all));
    }

    public ClientFileState Read(string path) => store.Read(path);

    public SettingsPreview Preview(string path, string text, IReadOnlyList<SettingValue> values)
    {
        var mistakes = new List<SettingMistake>();
        text = Put(text, values, mistakes.Add);
        return new(text, mistakes);
    }

    public async Task<IncomingSettings> LookAsync(Stream file, string name, string? place, Guid? addTo, CancellationToken ct)
    {
        var target = Path.GetExtension(name).ToLowerInvariant() is ".cfg" or ".zip" or ".7z" ? Config : PlaceOf(place);
        var saved = await folder.SaveAsync(file, ct);
        IReadOnlyList<UploadedSettings> read;
        try
        {
            lock (_lock) read = uploads.Read(saved, name, target);
        }
        finally
        {
            folder.Delete(saved);
        }

        lock (_lock)
        {
            var before = _waiting is { } waiting && waiting.Id == addTo ? waiting.Files : [];
            var paths = read.Select(f => f.Path).ToHashSet(StringComparer.OrdinalIgnoreCase);
            var all = before.Where(f => !paths.Contains(f.Path)).Concat(read).ToList();
            if (all.Count > SettingsUpload.MostFiles) throw new FileRefusedException($"These are over {SettingsUpload.MostFiles} files.");
            var id = Guid.NewGuid();
            _waiting = (id, all);
            var known = store.All();
            return new(id, all.Select(f => Compare(f, known)).ToList());
        }
    }

    public Task<string?> TakeAsync(Guid id) => writes.RunAsync(() =>
    {
        IReadOnlyList<UploadedSettings> files;
        lock (_lock)
        {
            if (_waiting is not { } waiting || waiting.Id != id)
                throw RefusedException.Conflict("This upload is not waiting any more. Choose the files again.");
            files = waiting.Files;
            _waiting = null;
        }
        foreach (var file in files) store.Put(file.Path, file.Text);
        return Resend();
    });

    public Task<(ClientFileState File, string? Trouble)> SaveAsync(string path, string version, SettingsChange change) => ChangeAsync(() =>
        store.Save(path, version, Put(change.Text, change.Values, mistake =>
            throw new FileRefusedException($"{mistake.Section}, \"{mistake.Key}\": {mistake.Message} Nothing was saved.")), change.Choices, change.Send));

    public Task<(ClientFileState File, string? Trouble)> AgainAsync(string path, string version, string section, string key) =>
        ChangeAsync(() => store.Again(path, version, section, key));

    public Task<(ClientFileState File, string? Trouble)> UndoAsync(string path, string version) => ChangeAsync(() => store.Undo(path, version));

    public Task<string?> RemoveAsync(string path, string version) => writes.RunAsync(() =>
    {
        store.Remove(path, version);
        return Resend();
    });

    private Task<(ClientFileState, string?)> ChangeAsync(Func<ClientFileState> change) => writes.RunAsync(() => (change(), Resend()));

    /// <summary>The change is saved already, so an error here is told and does not undo it.</summary>
    private string? Resend()
    {
        try
        {
            changed.ModsChanged(mods.Load());
            return null;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            return "It was saved, but players do not get it yet: " + e.Message;
        }
    }

    private static string Put(string text, IReadOnlyList<SettingValue> values, Action<SettingMistake> refuse)
    {
        if (values.Count == 0) return text;
        var entries = new CfgText(text).Entries.ToDictionary(entry => (entry.Section, entry.Key));
        foreach (var (section, key, value) in values)
        {
            var mistake = !entries.TryGetValue((section, key), out var entry)
                ? "This setting is not in the file any more." : SettingCheck.Mistake(entry, value.Trim());
            if (mistake is null) text = new CfgText(text).With(section, key, value);
            else refuse(new(section, key, mistake));
        }
        return text;
    }

    private string PlaceOf(string? place) => ClientModNames.Folders(mods.Load()).FirstOrDefault(f => f == place)
        ?? throw new RefusedException(StatusCodes.Status400BadRequest, "Choose the folder that this file belongs in.");

    private static IncomingFile Compare(UploadedSettings file, IReadOnlyList<ClientFileState> known)
    {
        var old = known.FirstOrDefault(k => k.Path.Equals(file.Path, StringComparison.OrdinalIgnoreCase));
        var warning = UploadRules.Warning(file.Path);
        if (old is null || old.Whole) return new(file.Path, old is null, [], [], warning);
        var (before, after) = (NamesOf(old.Text), NamesOf(file.Text));
        return new(file.Path, false, after.Except(before).ToList(), before.Except(after).ToList(), warning);
    }

    private static List<string> NamesOf(string text) => new CfgText(text).Entries.Select(e => $"{e.Section}: {e.Key}").ToList();

    private string? Warning(IReadOnlyList<ClientFileState> all)
    {
        var held = ServerSettingsFiles.Needed.Concat(all.Where(file => file is { Whole: true, Send: true }).Select(ServerSettingsFiles.SentAs))
            .Where(path => !sync.Sends(path)).ToList();
        return held.Count == 0 ? null
            : $"NarcoNet is not set to send everything here to every player. It holds back: {string.Join(", ", held)}. Change that on the NarcoNet tab.";
    }
}
