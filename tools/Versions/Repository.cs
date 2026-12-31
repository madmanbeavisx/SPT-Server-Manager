using System.Text.RegularExpressions;
using Manager.Core.Updates;

namespace Versions;

/// <summary>The files of this repository that name versions.</summary>
internal sealed partial class Repository(string root)
{
    private static readonly string[] Projects = ["src/Manager.Core/Manager.Core.csproj", "src/Manager.Web/Manager.Web.csproj", "src/SaveOnClose/SaveOnClose.csproj",
        "src/ServerSettings/Directory.Build.props"];

    public TestedPair Pair => TestedPair.Parse(Read("versions.json"));

    public string Version => VersionOf(Projects[0]);

    /// <summary>Puts a new pair everywhere, as a new small version of the manager, and returns that version.</summary>
    public string Take(TestedPair next)
    {
        var old = Pair;
        var parts = Version.Split('.');
        var version = $"{parts[0]}.{parts[1]}.{int.Parse(parts[2]) + 1}";

        foreach (var project in Projects) Change(project, $"<Version>{VersionOf(project)}</Version>", $"<Version>{version}</Version>");
        Change("docker/Dockerfile", $"server-csharp:{old.Spt}@{old.SptImage}", $"server-csharp:{next.Spt}@{next.SptImage}");
        File.WriteAllText(At("versions.json"), next.ToString());
        Change("CHANGELOG.md", "# Changelog\n", $"# Changelog\n\n## {version}\n\n{Notes(old, next)}");
        return version;
    }

    /// <summary>What the changelog says about a version.</summary>
    public string NotesOf(string version)
    {
        var text = Read("CHANGELOG.md");
        var title = $"\n## {version}\n";
        var start = text.IndexOf(title, StringComparison.Ordinal);
        if (start < 0) throw new InvalidOperationException($"CHANGELOG.md says nothing about {version}.");
        start += title.Length;
        var end = text.IndexOf("\n## ", start, StringComparison.Ordinal);
        return (end < 0 ? text[start..] : text[start..end]).Trim() + "\n";
    }

    private static string Notes(TestedPair old, TestedPair next)
    {
        var notes = "";
        if (next.Spt != old.Spt)
            notes += $"- SPT {next.Spt} instead of {old.Spt}. Players need it too. What changed: https://github.com/sp-tushonka/build/releases/tag/{next.Spt}\n";
        if (next.Fika != old.Fika) notes += $"- Fika {next.Fika} instead of {old.Fika}. It is updated by itself, and players need the new pack.\n";
        return notes + $"- Tested with SPT {next.Spt} and Fika {next.Fika} together.\n";
    }

    private string VersionOf(string project) => OwnVersion().Match(Read(project)).Groups[1].Value;

    private void Change(string file, string from, string to)
    {
        var text = Read(file);
        var at = text.IndexOf(from, StringComparison.Ordinal);
        if (at < 0) throw new InvalidOperationException($"{file} does not have: {from.Trim()}");
        File.WriteAllText(At(file), text[..at] + to + text[(at + from.Length)..]);
    }

    private string Read(string file) => File.ReadAllText(At(file)).ReplaceLineEndings("\n");

    private string At(string file) => Path.Combine(root, file);

    [GeneratedRegex("<Version>([0-9.]+)</Version>")]
    private static partial Regex OwnVersion();
}
