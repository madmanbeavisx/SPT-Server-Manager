using System.Diagnostics;

namespace Manager.Core.Headless;

/// <summary>A file of the game: where it is, and its path in the shared copy.</summary>
internal sealed record GameFile(string From, string To, long Size, DateTime Changed);

/// <summary>The user's own SPT game, which was checked to be complete and of the right version. It is only read.</summary>
public sealed class GameSource
{
    internal const string Data = "EscapeFromTarkov_Data", OwnData = "il2cpp_data";

    private const string Core = "BepInEx/plugins/sptushonka/SPTushonka.Core.dll";

    private static readonly string[] Needed =
        ["EscapeFromTarkov.exe", "GameAssembly.dll", $"{Data}/{OwnData}/Metadata/global-metadata.dat", "BepInEx/core/BepInEx.Core.dll", Core];

    /// <summary>What a client gets besides the game's data. The user's own mods, settings and profiles are not in it.</summary>
    private static readonly string[] Folders =
        ["D3D12", "dotnet", "BepInEx/core", "BepInEx/interop", "BepInEx/unity-libs", "BepInEx/plugins/sptushonka", $"{Data}/{OwnData}"];
    private static readonly string[] Files = ["BepInEx/patchers/sptushonka-prepatch.dll"];
    private static readonly string[] Endings = [".dll", ".exe", ".ini", ".config", ".spt-bak"];

    private GameSource(string folder, string version) => (Folder, Version) = (folder, version);

    public string Folder { get; }
    public string Version { get; }

    /// <param name="versionOf">Reads the version of a file. Null for the usual way.</param>
    public static GameSource Check(string folder, string sptVersion, Func<string, string?>? versionOf = null)
    {
        if (!Path.IsPathFullyQualified(folder) || !Directory.Exists(folder))
            throw new HeadlessRefusedException("There is no such folder on this computer. Give the whole path, such as D:\\SPT.");
        folder = Path.TrimEndingDirectorySeparator(Path.GetFullPath(folder));
        if (Needed.FirstOrDefault(name => !Path.Exists(Path.Combine(folder, name))) is { } missing)
            throw new HeadlessRefusedException($"This is not a complete SPT game: {missing} is missing. Choose the folder with EscapeFromTarkov.exe.");

        var version = (versionOf ?? VersionOf)(Path.Combine(folder, Core));
        return version == sptVersion ? new GameSource(folder, version)
            : throw new HeadlessRefusedException($"The game has SPT {version ?? "of an unknown version"}, but this server has SPT {sptVersion}. They must be the same.");
    }

    /// <summary>Everything a shared copy is made of. Links in the user's folder are followed.</summary>
    internal List<GameFile> List()
    {
        var files = new List<GameFile>();
        foreach (var file in Directory.EnumerateFiles(Folder).Where(file => IsProgram(Path.GetFileName(file)))) Add(file, GameCopy.BaseName);
        foreach (var name in Files) if (File.Exists(Path.Combine(Folder, name))) Add(Path.Combine(Folder, name), GameCopy.BaseName);
        foreach (var name in Folders) AddAll(Path.Combine(Folder, name), GameCopy.BaseName);

        var data = Path.Combine(Folder, Data);
        foreach (var file in Directory.EnumerateFiles(data)) Add(file, "");
        foreach (var name in Directory.EnumerateDirectories(data).Where(name => Path.GetFileName(name) != OwnData)) AddAll(name, "");
        return files;

        void AddAll(string folder, string under)
        {
            if (!Directory.Exists(folder)) return;
            foreach (var file in Directory.EnumerateFiles(folder, "*", SearchOption.AllDirectories)) Add(file, under);
        }

        void Add(string file, string under)
        {
            var info = new FileInfo(file);
            files.Add(new GameFile(file, Path.Combine(under, Path.GetRelativePath(Folder, file)), info.Length, info.LastWriteTimeUtc));
        }
    }

    private static bool IsProgram(string name) => name == ".doorstop_version"
        || Endings.Any(end => name.EndsWith(end, StringComparison.OrdinalIgnoreCase)) && !name.Contains("installer", StringComparison.OrdinalIgnoreCase);

    private static string? VersionOf(string file)
    {
        var info = FileVersionInfo.GetVersionInfo(file);
        return info.FileVersion is null ? null : $"{info.FileMajorPart}.{info.FileMinorPart}.{info.FileBuildPart}";
    }
}
