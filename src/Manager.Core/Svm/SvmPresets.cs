using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Manager.Core.Files;
using Manager.Core.Mods;
using Manager.Core.Server;
using static Manager.Core.Mods.LinkSafeFiles;

namespace Manager.Core.Svm;

/// <param name="Active">The preset that SPT uses when it starts, or null for none.</param>
/// <param name="Languages">Those that the installed SVM has files for.</param>
public sealed record SvmView(string Version, string? Active, IReadOnlyList<string> Presets, IReadOnlyList<string> Languages);

/// <param name="Version">Says which content this is. Needed to save.</param>
public sealed record SvmPresetView(string Name, string Version, bool CanUndo, string Notes, IReadOnlyDictionary<string, JsonNode> Values);

/// <summary>
/// The presets of SVM (Server Value Modifier), and which one is used. Saving and undoing goes through the
/// <see cref="FileEditor"/>, as for any other file. SVM's folder can be written to by all of SPT's mods, so nothing goes
/// through a link.
/// </summary>
public sealed partial class SvmPresets(ManagerPaths paths, FileEditor editor, SvmCatalogue catalogue)
{
    private const string Dll = "ServerValueModifier.dll";
    private const string Presets = "Presets", Extension = ".json", None = "null";
    private const string LoaderFolder = "Loader", LoaderFile = "loader.json", Selected = "CurrentlySelectedPreset";

    /// <summary>What is installed, or null if SVM is not.</summary>
    public SvmView? Find()
    {
        if (Folder() is not { } folder) return null;
        var version = FileVersionInfo.GetVersionInfo(Path.Combine(folder, Dll)).ProductVersion?.Split('+')[0] ?? "";
        return new SvmView(version, Active(folder), Names(folder), LanguageFiles(folder).Select(file => file.Name).ToList());
    }

    public SvmPresetView Open(string name)
    {
        var file = editor.Read(PathOf(Installed(), Existing(Installed(), name)));
        return Show(name, file, new SvmPreset(file.Text, catalogue));
    }

    public SvmPresetView Save(string name, string version, IReadOnlyDictionary<string, JsonElement> changes, string notes)
    {
        var path = PathOf(Installed(), Existing(Installed(), name));
        var file = editor.Read(path);
        if (file.Version != version) throw new FileChangedException();
        var preset = new SvmPreset(file.Text, catalogue);
        preset.Set(changes, notes);
        return Show(name, editor.Save(path, preset.Text, version), preset);
    }

    /// <param name="from">The preset to begin with, or null for one in which nothing is turned on.</param>
    public SvmPresetView Create(string name, string? from, IReadOnlyDictionary<string, JsonElement> changes, string notes)
    {
        var folder = Installed();
        var preset = from is null ? SvmPreset.Empty(catalogue)
            : new SvmPreset(editor.Read(PathOf(folder, Existing(folder, from))).Text, catalogue);
        preset.Set(changes, notes);
        return Add(folder, name, preset);
    }

    /// <summary>Adds a preset that was made elsewhere, such as with SVM's own program.</summary>
    public SvmPresetView Import(string name, string text)
    {
        var preset = new SvmPreset(text.TrimStart('\uFEFF'), catalogue);
        return Add(Installed(), name, preset);
    }

    /// <summary>The preset's file, to keep or to pass on.</summary>
    public string Export(string name) => editor.Read(PathOf(Installed(), Existing(Installed(), name))).Text;

    public SvmPresetView Undo(string name, string version)
    {
        var file = editor.Undo(PathOf(Installed(), Existing(Installed(), name)), version);
        return Show(name, file, new SvmPreset(file.Text, catalogue));
    }

    /// <summary>Makes SPT use a preset, or none, from its next start on.</summary>
    public void Use(string? name)
    {
        var folder = Installed();
        if (name is not null) Open(name); // SPT would only say so in its log if the preset cannot be read.
        var loader = Path.Combine(folder, LoaderFolder);
        if (IsLink(loader)) throw new FileRefusedException("SVM's Loader folder is a link, so the preset cannot be chosen here.");
        Directory.CreateDirectory(loader);
        ConfigFiles.Write(Path.Combine(loader, LoaderFile), new JsonObject { [Selected] = name ?? None });
    }

    public void Delete(string name)
    {
        var folder = Installed();
        name = Existing(folder, name);
        if (Active(folder) == name) throw new FileRefusedException("This preset is in use. Choose another one first.");
        LinkSafeFiles.Delete(Path.Combine(folder, Presets, name + Extension));
    }

    /// <summary>One of SVM's language files, or null if it is not there any more.</summary>
    public Stream? OpenLanguage(string name) =>
        Folder() is { } folder && LanguageFiles(folder).FirstOrDefault(file => file.Name == name) is { File: not null } found ? File.OpenRead(found.File) : null;

    private SvmPresetView Add(string folder, string name, SvmPreset preset)
    {
        name = name.Trim();
        if (!GoodName().IsMatch(name) || name.Equals(None, StringComparison.OrdinalIgnoreCase))
            throw new FileRefusedException("Choose a name of up to 60 letters, digits, spaces, - and _.");
        // SVM's own program runs on Windows, where these would be the same file.
        if (Names(folder).Contains(name, StringComparer.OrdinalIgnoreCase)) throw new FileRefusedException($"There is a preset named {name} already.");
        var presets = Path.Combine(folder, Presets);
        if (IsLink(presets)) throw new FileRefusedException("SVM's Presets folder is a link, so presets cannot be saved here.");
        Directory.CreateDirectory(presets);
        var content = Encoding.UTF8.GetBytes(preset.Text);
        if (content.Length > FileEditor.MaxBytes) throw new FileRefusedException("This preset is too large.");
        ConfigFiles.Replace(Path.Combine(presets, name + Extension), content);
        return Show(name, editor.Read(PathOf(folder, name)), preset);
    }

    private static SvmPresetView Show(string name, FileText file, SvmPreset preset) =>
        new(name, file.Version, file.CanUndo, preset.Notes, preset.Values());

    private string? Folder() => IsLink(paths.UserMods) || !Directory.Exists(paths.UserMods) ? null
        : Directory.GetDirectories(paths.UserMods).Order(StringComparer.Ordinal)
            .FirstOrDefault(folder => !IsLink(folder) && File.Exists(Path.Combine(folder, Dll)));

    private string Installed() => Folder() ?? throw new FileRefusedException("SVM is not installed any more.");

    private static string Existing(string folder, string name) =>
        Names(folder).Contains(name) ? name : throw new FileRefusedException($"There is no preset named {name} any more.");

    private static List<string> Names(string folder)
    {
        var presets = Path.Combine(folder, Presets);
        if (IsLink(presets) || !Directory.Exists(presets)) return [];
        return Directory.GetFiles(presets)
            .Where(file => Path.GetExtension(file) == Extension && !IsLink(file) && !IsSpecial(file))
            .Select(file => Path.GetFileNameWithoutExtension(file))
            .Order(StringComparer.OrdinalIgnoreCase).ToList();
    }

    /// <summary>The chosen preset, also if its file is missing.</summary>
    private static string? Active(string folder)
    {
        if (IsLink(Path.Combine(folder, LoaderFolder))) return null;
        ConfigFiles.Read(Path.Combine(folder, LoaderFolder, LoaderFile), out var loader);
        var name = ((loader as JsonObject)?[Selected] as JsonValue)?.TryGetValue(out string? text) == true ? text : null;
        return string.IsNullOrEmpty(name) || name.Equals(None, StringComparison.OrdinalIgnoreCase) ? null : name;
    }

    private static List<(string Name, string File)> LanguageFiles(string folder)
    {
        var languages = Path.Combine(folder, "Languages");
        if (IsLink(languages) || !Directory.Exists(languages)) return [];
        return Directory.GetDirectories(languages).Where(language => !IsLink(language))
            .Select(language => (Name: Path.GetFileName(language), File: Directory.GetFiles(language, "Dictionary-*.xaml").Order(StringComparer.Ordinal).FirstOrDefault()))
            .Where(language => language.File is not null && !IsLink(language.File) && !IsSpecial(language.File))
            .Select(language => (language.Name, language.File!))
            .OrderBy(language => language.Name, StringComparer.Ordinal).ToList();
    }

    private static string PathOf(string folder, string name) => $"server/{Path.GetFileName(folder)}/{Presets}/{name}{Extension}";

    [GeneratedRegex(@"^[\p{L}\p{Nd}_](?:[\p{L}\p{Nd}_ -]{0,58}[\p{L}\p{Nd}_-])?$")]
    private static partial Regex GoodName();
}
