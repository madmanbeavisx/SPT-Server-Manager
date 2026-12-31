using System.Text.RegularExpressions;
using Manager.Core.Mods;

namespace Manager.Core.ClientSettings;

/// <summary>Finds out which client mod a settings file belongs to.</summary>
public static partial class ClientModNames
{
    /// <summary>The mod's name as well as it can be told, and whether it is installed by the manager.</summary>
    public static (string Name, bool Installed) Of(string path, string text, IReadOnlyList<InstalledMod> mods)
    {
        var parts = path.Split('/');
        var top = parts.Length > 3 ? parts[2] : null;
        var stem = Path.GetFileNameWithoutExtension(parts[^1]);
        // BepInEx names the file after the plugin, and says the plugin's name at the top.
        var named = Header().Match(text) is { Success: true } match ? match.Groups[1].Value : null;

        var mod = parts[1] == "config"
            ? mods.FirstOrDefault(m => top is null && m.Guid.Equals(stem, StringComparison.OrdinalIgnoreCase))
                ?? mods.FirstOrDefault(m => new[] { named, top }.Any(name => name is not null && IsSame(name, m.Name)))
            : mods.FirstOrDefault(m => m.ClientFiles.Any(file => IsBeside(file.Path, parts)));
        return mod is null ? (named ?? top ?? stem, false) : (mod.Name, true);
    }

    /// <summary>The folders that a single file can be put in: BepInEx/config and those of the installed client mods.</summary>
    public static IReadOnlyList<string> Folders(IReadOnlyList<InstalledMod> mods) =>
    [
        "BepInEx/config",
        .. mods.SelectMany(mod => mod.ClientFiles).SelectMany(file => FoldersOf(file.Path))
            .Distinct(StringComparer.OrdinalIgnoreCase).Order(StringComparer.OrdinalIgnoreCase),
    ];

    private static IEnumerable<string> FoldersOf(string file)
    {
        var parts = file.Split('/');
        if (parts[0] != "BepInEx" || parts[1].ToLowerInvariant() is not ("plugins" or "patchers")) yield break;
        for (var length = 3; length < parts.Length; length++) yield return string.Join('/', parts.Take(length));
    }

    private static bool IsBeside(string file, string[] parts) =>
        file.StartsWith(string.Join('/', parts.Take(3)) + (parts.Length > 3 ? "/" : ""), StringComparison.OrdinalIgnoreCase);

    private static bool IsSame(string a, string b) => Letters(a) is { Length: > 0 } letters && letters == Letters(b);

    private static string Letters(string name) => string.Concat(name.Where(char.IsLetterOrDigit)).ToLowerInvariant();

    [GeneratedRegex(@"\A## Settings file was created by plugin (.+?) v[^\s]*\s*$", RegexOptions.Multiline)]
    private static partial Regex Header();
}
