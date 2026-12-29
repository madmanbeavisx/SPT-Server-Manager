using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;
using Manager.Core.Mods;
using Manager.Core.Server;

namespace Manager.Core.Install;

/// <param name="Refusal">Why the folder cannot be used, or null.</param>
/// <param name="Mods">The folders in user/mods.</param>
/// <param name="FikaFolder">The one that holds Fika, or null.</param>
/// <param name="GameIsThere">Whether the game is next to it.</param>
public sealed record SptFolderReport(
    string SptDir, string? Version, string? Refusal, IReadOnlyList<string> Mods, string? FikaFolder, string? FikaVersion, bool GameIsThere);

/// <summary>Takes over an SPT server that is there already. Its files stay as they are; the manager only learns about them.</summary>
/// <param name="isRunning">Whether an SPT in this folder runs.</param>
public sealed class ExistingSpt(string dataDir, string testedSpt, string testedFika, Func<string, bool> isRunning, TimeProvider time)
{
    private const string FikaDll = "FikaServer.dll", Unknown = "0.0.0";

    /// <summary>Changes nothing.</summary>
    public SptFolderReport Look(string typed)
    {
        var folder = typed.Trim().Trim('"');
        if (!Path.IsPathFullyQualified(folder)) return Refused(folder, "Enter the whole path of the folder.");
        folder = Path.TrimEndingDirectorySeparator(Path.GetFullPath(folder));
        if (!Directory.Exists(folder)) return Refused(folder, "There is no folder with this path.");

        var spt = new[] { folder, Path.Combine(folder, "SPT_Runtime") }.FirstOrDefault(f => File.Exists(Path.Combine(f, SptProgram.Name)));
        if (spt is null) return Refused(folder, $"There is no SPT server in this folder. It should have {SptProgram.Name}.");
        if (SptVersions.Installed(spt) is not { } version) return Refused(spt, "SPT's version cannot be read from its files.");
        var line = string.Join('.', testedSpt.Split('.').Take(2));
        if (!version.StartsWith(line + ".", StringComparison.Ordinal)) return Refused(spt, $"This is SPT {version}. This panel is for SPT {line}.", version);

        var paths = new ManagerPaths(spt, dataDir);
        foreach (var part in new[] { "", "user", "user/mods", "user/profiles", "SPT_Data", "SPT_Data/configs" })
            if (LinkSafeFiles.IsLink(Path.Combine(spt, part))) return Refused(spt, $"{(part == "" ? spt : part)} is a link. Use a folder without links.", version);
        if (isRunning(spt)) return Refused(spt, "SPT is running, or another program uses its port. Close it, then try again.", version);

        var mods = Directory.Exists(paths.UserMods)
            ? Directory.GetDirectories(paths.UserMods).Select(f => Path.GetFileName(f)).Where(f => f != SaveMod.Folder).Order(StringComparer.OrdinalIgnoreCase).ToList() : [];
        var fika = mods.FirstOrDefault(m => File.Exists(Path.Combine(paths.UserMods, m, FikaDll)));
        var fikaVersion = fika is null ? null : FileVersionInfo.GetVersionInfo(Path.Combine(paths.UserMods, fika, FikaDll)).ProductVersion?.Split('+')[0];
        var refusal = fikaVersion is not null && Forge.ModVersionOrder.Instance.Compare(fikaVersion, testedFika) > 0
            ? $"It has Fika {fikaVersion}, which is newer than this panel's {testedFika}. Get a newer version of this panel." : null;
        var game = new[] { spt, Path.GetDirectoryName(spt) }.Any(f => f is not null && File.Exists(Path.Combine(f, "EscapeFromTarkov.exe")));
        return new SptFolderReport(spt, version, refusal, mods, fika, fikaVersion, game);
    }

    /// <summary>
    /// Copies what will change, and puts Fika in the list of installed mods. The next start then updates it like any other
    /// mod, with a backup and an undo.
    /// </summary>
    public void TakeOver(SptFolderReport report)
    {
        var paths = new ManagerPaths(report.SptDir, dataDir);
        RefuseReadOnly(paths);

        var copy = Path.Combine(paths.Backups, "before-setup-" + time.GetUtcNow().ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture));
        while (Directory.Exists(copy)) copy += "-again";
        LinkSafeFiles.CopyContents(Path.Combine(report.SptDir, "SPT_Data", "configs"), Path.Combine(copy, "configs"));
        if (report.FikaFolder is { } folder) LinkSafeFiles.CopyContents(Path.Combine(paths.UserMods, folder), Path.Combine(copy, folder));

        ModList.SetAsideIfForeign(paths);
        var store = new ModStore(paths);
        var mods = store.Load();
        if (report.FikaFolder is { } fika && mods.All(m => m.ModId != FikaMods.Server))
            store.Save([.. mods, new InstalledMod(FikaMods.Server, "", "Fika", report.FikaVersion ?? Unknown, 0, true, [], FilesOf(paths, fika), [])]);
    }

    private static List<InstalledFile> FilesOf(ManagerPaths paths, string folder) => Directory
        .EnumerateFiles(Path.Combine(paths.UserMods, folder), "*", SearchOption.AllDirectories)
        .Select(file => (File: file, Path: Path.GetRelativePath(paths.UserMods, file).Replace('\\', '/')))
        .Select(f => new InstalledFile(f.Path, IsFikas(f.Path[(folder.Length + 1)..]) ? Hash(f.File) : ""))
        .ToList();

    // Everything else is the user's, such as Fika's settings and the list of friends. Without a hash an update keeps it.
    private static bool IsFikas(string path) =>
        path.EndsWith(".dll", StringComparison.OrdinalIgnoreCase) || path.StartsWith("assets/database/", StringComparison.OrdinalIgnoreCase);

    private static void RefuseReadOnly(ManagerPaths paths)
    {
        foreach (var folder in new[] { paths.SptDir, Path.Combine(paths.SptDir, "SPT_Data", "configs"), paths.UserMods, paths.Profiles })
        {
            try
            {
                Directory.CreateDirectory(folder);
                using var _ = new FileStream(Path.Combine(folder, $".{Path.GetRandomFileName()}.tmp"),
                    FileMode.CreateNew, FileAccess.Write, FileShare.None, 1, FileOptions.DeleteOnClose);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                throw new InstallFailedException($"{folder} cannot be written to by the user that this panel runs as. Change its rights, then try again.", e);
            }
        }
    }

    private static string Hash(string file)
    {
        using var stream = File.OpenRead(file);
        return Convert.ToHexStringLower(SHA256.HashData(stream));
    }

    private static SptFolderReport Refused(string folder, string why, string? version = null) => new(folder, version, why, [], null, null, false);
}

/// <summary>The list of installed mods when the manager gets another SPT.</summary>
internal static class ModList
{
    /// <summary>Sets the list aside if it names a mod that this SPT does not have, because then it is another server's.</summary>
    public static void SetAsideIfForeign(ManagerPaths paths)
    {
        if (new ModStore(paths).Load().All(mod => mod.ServerFiles.Count == 0
            || mod.ServerFiles.Any(file => File.Exists(Path.Combine(paths.UserMods, file.Path))))) return;
        File.Move(paths.ModsJson, $"{paths.ModsJson}.other-server-{Path.GetRandomFileName()}");
    }
}

public static class SptRunning
{
    /// <summary>Whether SPT's port is taken, or SPT runs from this folder at another port.</summary>
    public static bool In(string sptDir)
    {
        try
        {
            new FreePort(SptAddress.Port).Apply();
        }
        catch (IOException)
        {
            return true;
        }
        return Process.GetProcessesByName(Path.GetFileNameWithoutExtension("SPT.Server.exe")).Concat(Process.GetProcessesByName("SPT.Server.Linux"))
            .Any(process =>
            {
                using (process)
                {
                    try
                    {
                        return process.MainModule?.FileName is { } file
                            && string.Equals(Path.GetDirectoryName(file), sptDir, OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);
                    }
                    catch (Exception e) when (e is System.ComponentModel.Win32Exception or InvalidOperationException)
                    {
                        return false; // Somebody else's, or it has just ended.
                    }
                }
            });
    }
}
