using System.Globalization;
using System.Text.RegularExpressions;
using Manager.Core.Archives;
using Manager.Core.Forge;
using Manager.Core.GitHub;

namespace Manager.Core.Mods;

/// <summary>
/// Works out what installing an archive that was uploaded or came from GitHub involves, without changing anything. What cannot be done is refused
/// with a <see cref="ModRefusedException"/>.
/// </summary>
public partial class UploadPlanner(ModArchive archives, IModFiles files, IModStore store, TimeProvider time)
{
    private const int LongestName = 80;

    private const string Unknown =
        "The manager cannot tell whether this mod works with this SPT version and Fika, or whether it needs other mods.";

    /// <param name="source">Null for an upload.</param>
    public ChangePlan Plan(string file, string? fileName, GitHubSource? source = null) =>
        Plan(file, fileName, source, store.Load(), []).Plan;

    /// <summary>The same, but it may take the place of a mod whose removal waits in the queue. It then has to go there too.</summary>
    /// <param name="queuedRemovals">The IDs of those mods.</param>
    public ChangePlan Plan(string file, string? fileName, GitHubSource? source, IReadOnlyList<int> queuedRemovals)
    {
        var installed = store.Load();
        try
        {
            return Plan(file, fileName, source, installed, []).Plan;
        }
        catch (ModRefusedException) when (installed.Any(m => queuedRemovals.Contains(m.ModId)))
        {
            var removed = installed.Where(m => queuedRemovals.Contains(m.ModId)).ToList();
            var plan = Plan(file, fileName, source, installed.Except(removed).ToList(), removed).Plan;
            return plan with
            {
                QueueOnly = true,
                Warnings = ["It takes the place of a mod whose removal is in the queue, so it has to go there too.", .. plan.Warnings],
            };
        }
    }

    /// <summary>The same for mods that other changes come before. Result is the mod as it will be then.</summary>
    /// <param name="removed">Mods that are removed first. They are not in <paramref name="installed"/>.</param>
    internal (ChangePlan Plan, InstalledMod Result) Plan(
        string file, string? fileName, GitHubSource? source, IReadOnlyList<InstalledMod> installed, IReadOnlyList<InstalledMod> removed)
    {
        var layout = archives.Inspect(file);
        var places = PlacesOf(layout.Server.Values, layout.Client.Values);

        // A file in common is a surer sign than a folder, in which a mod may only add something to another one.
        var others = installed.Where(m => !FikaMods.Contains(m.ModId)).ToList();
        var before = others.Where(m => SharesFile(m, layout)).ToList();
        if (before.Count == 0) before = others.Where(m => !UploadedMods.IsFromForge(m) && SharesPlace(m, places)).ToList();
        if (before.Count > 1)
            throw new ModRefusedException(
                $"This archive has files of {string.Join(" and ", before.Select(m => m.Name))}. Remove all but one of them first.");
        var previous = before.SingleOrDefault();
        var id = previous?.ModId ?? UploadedMods.NextId([.. installed, .. removed]);
        files.RefuseTaken(id, layout, installed, removed);

        var name = previous is { ModId: > 0 } ? previous.Name : NameOf(fileName);
        var version = source?.Version ?? time.GetUtcNow().ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        var warnings = new List<string> { Unknown };
        if (previous is not null)
            warnings.Insert(0, UploadedMods.IsFromForge(previous)
                ? $"This replaces {previous.Name} {previous.Version} from the Forge. "
                    + (source is null ? "It then gets no updates from there. " : "Its updates then come from GitHub. ")
                    + "Settings you changed in its server files are kept."
                : $"This replaces {previous.Name}{(previous.Source is null ? ", uploaded" : "")} {previous.Version}. "
                    + "Settings you changed in its server files are kept."
                    + (previous.Source is not null && source is null ? " It no longer gets updates from GitHub." : ""));

        var change = new ModChange(
            previous is null ? ChangeKind.Install : ChangeKind.Update, id, previous?.Guid ?? "", name,
            new ForgeVersion(0, version, "", null, "unknown"), previous?.DependsOn ?? [], new UploadedArchive(file, places), source);
        var result = new InstalledMod(
            id, change.Guid, name, version, 0, false, change.DependsOn, Files(layout.Server.Values), Files(layout.Client.Values), source,
            OwnFile: source is null && id > 0);
        return (new ChangePlan(Guid.NewGuid(), [change], warnings), result);

        static List<InstalledFile> Files(IEnumerable<string> paths) => paths.Select(path => new InstalledFile(path, "")).ToList();
    }

    /// <summary>Refuses an update that has no folder in common with the mod, because it holds another one.</summary>
    public void RefuseAnother(string file, InstalledMod mod)
    {
        var layout = archives.Inspect(file);
        if (!SharesPlace(mod, PlacesOf(layout.Server.Values, layout.Client.Values)))
            throw new ModRefusedException("The newest release seems to hold another mod.");
    }

    /// <summary>A mod's name from the file of a release, such as "Mod-1.0.zip".</summary>
    public static string NameWithoutVersion(string fileName)
    {
        var name = NameOf(fileName);
        var bare = VersionAtEnd().Replace(name, "");
        return bare.Length == 0 ? name : bare;
    }

    // Documents such as a license are in many mods.
    private static bool SharesFile(InstalledMod mod, ModLayout layout) =>
        Shares(mod.ServerFiles, layout.Server.Values) || Shares(mod.ClientFiles, layout.Client.Values);

    private static bool Shares(IReadOnlyList<InstalledFile> files, IEnumerable<string> incoming) =>
        files.Select(f => f.Path).Where(path => !DocumentFile.Is(path)).Intersect(incoming, StringComparer.OrdinalIgnoreCase).Any();

    private static bool SharesPlace(InstalledMod mod, IReadOnlyList<string> places) =>
        PlacesOf(mod.ServerFiles.Select(f => f.Path), mod.ClientFiles.Select(f => f.Path))
            .Intersect(places, StringComparer.OrdinalIgnoreCase).Any();

    // A mod's own folders, such as user/mods/X and BepInEx/plugins/X. Two versions of a mod have at least one in common.
    private static List<string> PlacesOf(IEnumerable<string> server, IEnumerable<string> client) =>
        server.Select(path => "user/mods/" + path.Split('/')[0])
            .Concat(client.Select(path => string.Join('/', path.Split('/').Take(3))))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

    private static string NameOf(string? fileName)
    {
        var name = (fileName ?? "").Split('/', '\\')[^1];
        foreach (var end in new[] { ".zip", ".7z" })
            if (name.EndsWith(end, StringComparison.OrdinalIgnoreCase)) name = name[..^end.Length];
        name = string.Concat(name.Select(c => char.IsControl(c) ? ' ' : c)).Trim();
        if (name.Length > LongestName) name = name[..LongestName].TrimEnd();
        return name.Length == 0 ? "Uploaded mod" : name;
    }

    [GeneratedRegex(@"[-_ .]*v?[0-9]+(\.[0-9]+)+([-+.][0-9A-Za-z]+)*\z", RegexOptions.IgnoreCase)]
    private static partial Regex VersionAtEnd();
}
