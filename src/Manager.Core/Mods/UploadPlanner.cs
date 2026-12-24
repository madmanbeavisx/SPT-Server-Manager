using System.Globalization;
using Manager.Core.Archives;
using Manager.Core.Forge;

namespace Manager.Core.Mods;

/// <summary>
/// Works out what installing an uploaded archive involves, without changing anything. What cannot be done is refused
/// with a <see cref="ModRefusedException"/>.
/// </summary>
public class UploadPlanner(ModArchive archives, IModFiles files, IModStore store, TimeProvider time)
{
    private const int LongestName = 80;

    public ChangePlan Plan(string file, string? fileName)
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
        var day = time.GetUtcNow().ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        var warnings = new List<string>
        {
            "This file is not from the Forge. The manager cannot tell whether it works with this SPT version and Fika, or whether it needs other mods.",
        };
        if (previous is not null)
            warnings.Insert(0, $"This replaces {previous.Name}, uploaded {previous.Version}. Settings you changed in its server files are kept.");

        var change = new ModChange(
            previous is null ? ChangeKind.Install : ChangeKind.Update, id, "", name,
            new ForgeVersion(0, day, "", null, "unknown"), [], new UploadedArchive(file, places));
        return new ChangePlan(Guid.NewGuid(), [change], warnings);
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
}
