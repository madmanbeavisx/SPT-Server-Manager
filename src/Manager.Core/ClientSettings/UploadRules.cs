using Manager.Core.Archives;
using Manager.Core.Files;

namespace Manager.Core.ClientSettings;

/// <summary>Which files may be sent to players as settings.</summary>
public static class UploadRules
{
    private const string Own = "ServerSettings";
    private static readonly string[] Folders = ["config", "plugins", "patchers"];

    private static readonly HashSet<string> OfOnePc = new(StringComparer.OrdinalIgnoreCase)
    {
        "BepInEx.cfg", "com.madmanbeavis.narconet.cfg", "com.madmanbeavis.sptservermanager.cfg", "ServerSettings.received.json",
    };

    /// <summary>The path as it is kept, or a <see cref="FileRefusedException"/>.</summary>
    public static string Check(string path)
    {
        string[] parts;
        try
        {
            parts = ArchivePaths.Split(path);
        }
        catch (ModRefusedException)
        {
            throw new FileRefusedException("This file has an unsafe path.");
        }
        var name = parts[^1];
        // Players use Windows, which does not know these names or reads them as others.
        if (parts.Any(part => part.AsSpan().IndexOfAny("<>\"|?*") >= 0 || part[^1] is '.' or ' '))
            throw new FileRefusedException($"{name} has a name that Windows does not allow.");
        if (parts.Length < 3 || !Same(parts[0], "BepInEx") || Folders.FirstOrDefault(f => Same(f, parts[1])) is not { } folder)
            throw new FileRefusedException($"{name} is not in BepInEx/config, BepInEx/plugins or BepInEx/patchers.");
        if (!EditableText.HasRightType(name))
            throw new FileRefusedException($"{name} is not a settings file. Install mods on the Mods tab.");
        if (parts.Length == 3 && folder == "config" && OfOnePc.Contains(name) || folder != "config" && Same(parts[2], Own))
            throw new FileRefusedException($"{name} belongs to one computer or to the tools themselves, so it cannot be sent to players.");
        return string.Join('/', parts[2..].Prepend(folder).Prepend("BepInEx"));
    }

    /// <summary>What to know before sending this file, or null.</summary>
    public static string? Warning(string path) => Same(path, "BepInEx/config/com.fika.core.cfg")
        ? "Fika's file also has network settings of one player, such as Force IP and Force Bind IP. Leave those as the player's own." : null;

    private static bool Same(string a, string b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);
}
