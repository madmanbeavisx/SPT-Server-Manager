using Manager.Core.Files;
using Manager.Core.Packs;
using Manager.Core.Server;
using static Manager.Core.Mods.LinkSafeFiles;

namespace Manager.Core.NarcoNet;

/// <summary>
/// NarcoNet's config.yaml on the disk, for changes that come with others and not from an editor. Works only with a
/// NarcoNet that knows groups.
/// </summary>
public sealed class SyncConfigFile(SyncSettings settings, ManagerPaths paths) : IGroupOnlyFiles
{
    /// <summary>Whether there is a NarcoNet that knows groups, with settings to change.</summary>
    public bool IsThere => settings.Find()?.HasGroups == true;

    /// <summary>The names of the groups, in the order in which NarcoNet looks for a player.</summary>
    public IReadOnlyList<string> Groups() => new SyncConfig(Text()).Groups().Select(group => group.Name).ToList();

    /// <summary>What happens with a file, for everyone and for each group.</summary>
    public (FileSending Everyone, IReadOnlyDictionary<string, FileSending> Groups, bool OnlyForGroups) Says(string path)
    {
        var config = new SyncConfig(Text());
        return (config.FileSendingOf(path), config.Groups().ToDictionary(group => group.Name, group => config.FileSendingOf(path, group.Name),
            StringComparer.OrdinalIgnoreCase), config.IsForGroups(path));
    }

    /// <summary>Makes all the changes or none.</summary>
    /// <param name="keepOldAs">Where to keep the text from before, if something is changed.</param>
    public void Change(IEnumerable<SyncChange> changes, string? keepOldAs = null)
    {
        var file = Find();
        var before = File.ReadAllBytes(file);
        var old = EditableText.Decode(before);
        var text = changes.Aggregate(old, settings.Change).ReplaceLineEndings(old.Contains("\r\n") ? "\r\n" : "\n");
        byte[] after = [.. before.AsSpan().StartsWith(EditableText.Mark) ? EditableText.Mark : [], .. EditableText.Encode(text)];
        if (after.AsSpan().SequenceEqual(before)) return;
        if (keepOldAs is not null) ConfigFiles.Replace(keepOldAs, before);
        ConfigFiles.Replace(file, after);
    }

    public Func<string, bool> Read()
    {
        if (!IsThere) return _ => false;
        try
        {
            var config = new SyncConfig(Text());
            config.IsForGroups("BepInEx"); // Reads all of it, so that trouble shows now.
            return config.IsForGroups;
        }
        catch (Exception e) when (e is FileRefusedException or IOException or UnauthorizedAccessException)
        {
            throw new InvalidDataException("It cannot be told which mods are for one group only. " + e.Message, e);
        }
    }

    private string Text() => EditableText.Decode(File.ReadAllBytes(Find()));

    private string Find()
    {
        if (settings.Find() is not { HasGroups: true } install) throw new FileRefusedException("There is no NarcoNet that knows groups.");
        var file = Path.Combine(paths.UserMods, install.Folder, install.ConfigFile!);
        return IsLink(file) || IsSpecial(file) ? throw new FileRefusedException("NarcoNet's config.yaml is not a normal file.") : file;
    }
}
