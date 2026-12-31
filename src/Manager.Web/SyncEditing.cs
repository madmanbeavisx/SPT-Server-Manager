using Manager.Core.Files;
using Manager.Core.NarcoNet;

namespace Manager.Web;

/// <param name="Trouble">Why the settings cannot be shown, or what went wrong after a change. Otherwise null.</param>
/// <param name="View">Null if they cannot be shown.</param>
/// <param name="HasGroups">Whether this NarcoNet knows groups.</param>
internal sealed record SyncState(bool Installed, string? Trouble = null, string? Version = null, bool CanUndo = false, SyncView? View = null,
    bool HasGroups = false);

/// <summary>NarcoNet's settings on the page. They are saved like any other file, so Edit files can undo them too.</summary>
internal interface ISyncEditing
{
    bool IsInstalled { get; }
    SyncState Read();

    /// <summary>Whether every player gets the file with this path. True if that cannot be told.</summary>
    bool Sends(string path);

    IReadOnlyList<SyncFile> Browse(string path);
    Task<SyncState> ChangeAsync(SyncChange change, string version);
    Task<SyncState> UndoAsync(string version);
}

internal sealed class SyncEditing(SyncSettings settings, IFileEditing files) : ISyncEditing
{
    private const string OnlyYaml = "config.yaml";

    public bool IsInstalled => settings.Find() is not null;

    public SyncState Read()
    {
        if (settings.Find() is not { } install) return new SyncState(false);
        if (install.ConfigFile is null) return new SyncState(true, "NarcoNet makes its settings when SPT starts with it for the first time.");
        if (install.ConfigFile != OnlyYaml)
            return new SyncState(true, $"NarcoNet uses {install.ConfigFile} here. This page can only change {OnlyYaml}, so use Edit files for it.");
        try
        {
            return Show(install, files.Read(PathOf(install)));
        }
        catch (FileRefusedException e)
        {
            return new SyncState(true, e.Message);
        }
    }

    public bool Sends(string path)
    {
        if (settings.Find() is not { ConfigFile: OnlyYaml } install) return true;
        try
        {
            return SyncSettings.IsSent(files.Read(PathOf(install)).Text, path, install.HasGroups);
        }
        catch (FileRefusedException)
        {
            return true;
        }
    }

    public IReadOnlyList<SyncFile> Browse(string path) => settings.Browse(path);

    public async Task<SyncState> ChangeAsync(SyncChange change, string version)
    {
        var install = Installed();
        if (!install.HasGroups && change is AddGroup or ChangeGroup or RemoveGroup or SetSending { Group: not null } or SetFileRules)
            throw new FileRefusedException($"Groups need NarcoNet {SyncInstall.WithGroups}.");
        var path = PathOf(install);
        var file = files.Read(path);
        if (file.Version != version) throw Changed();
        // Read again, as what is chosen for client mods may have been written into it as well.
        var saved = await files.SaveAsync(path, settings.Change(file.Text, change), version);
        return Show(install, files.Read(path) with { Trouble = saved.Trouble });
    }

    public async Task<SyncState> UndoAsync(string version)
    {
        var install = Installed();
        var undone = await files.UndoAsync(PathOf(install), version);
        return Show(install, files.Read(PathOf(install)) with { Trouble = undone.Trouble });
    }

    private SyncState Show(SyncInstall install, FileText file) =>
        new(true, file.Trouble, file.Version, file.CanUndo, settings.View(file.Text, install.HasGroups), install.HasGroups);

    private SyncInstall Installed() =>
        settings.Find() is { ConfigFile: OnlyYaml } install ? install : throw Changed();

    private static string PathOf(SyncInstall install) => $"server/{install.Folder}/{OnlyYaml}";

    private static RefusedException Changed() =>
        RefusedException.Conflict("NarcoNet's settings were changed by something else. Look at them and try again.");
}
