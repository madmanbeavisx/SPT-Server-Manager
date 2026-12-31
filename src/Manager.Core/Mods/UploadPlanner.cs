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

    public const string FromGitHub =
        "This mod is from GitHub, not from the Forge. The manager cannot tell whether it works with this SPT version and Fika, or whether it needs other mods.";

    private const string Uploaded =
        "This file is not from the Forge. The manager cannot tell whether it works with this SPT version and Fika, or whether it needs other mods.";

    /// <param name="source">Null for an upload.</param>
    public ChangePlan Plan(string file, string? fileName, GitHubSource? source = null)
    {
        var layout = archives.Inspect(file);
        var installed = store.Load();
        var places = PlacesOf(layout.Server.Values, layout.Client.Values);

        var before = installed.Where(m => UploadedMods.Contains(m.ModId) && SharesPlace(m, places)).ToList();
        if (before.Count > 1)
            throw new ModRefusedException(
                $"This archive has files of {string.Join(" and ", before.Select(m => m.Name))}. Remove all but one of them first.");
        var previous = before.SingleOrDefault();
        var id = previous?.ModId ?? UploadedMods.NextId(installed);
        files.RefuseTaken(id, layout, installed);

        var name = NameOf(fileName);
        var version = source?.Version ?? time.GetUtcNow().ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        var warnings = new List<string> { source is null ? Uploaded : FromGitHub };
        if (previous is not null)
            warnings.Insert(0, $"This replaces {previous.Name}{(previous.Source is null ? ", uploaded" : "")} {previous.Version}. "
                + "Settings you changed in its server files are kept."
                + (previous.Source is not null && source is null ? " It no longer gets updates from GitHub." : ""));

        var change = new ModChange(
            previous is null ? ChangeKind.Install : ChangeKind.Update, id, "", name,
            new ForgeVersion(0, version, "", null, "unknown"), [], new UploadedArchive(file, places), source);
        return new ChangePlan(Guid.NewGuid(), [change], warnings);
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
