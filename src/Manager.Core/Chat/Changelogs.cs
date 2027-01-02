using Manager.Core.Archives;
using Manager.Core.Forge;
using Manager.Core.GitHub;
using Manager.Core.Mods;

namespace Manager.Core.Chat;

/// <summary>Finds what is new in a mod, wherever it came from (Facade). The texts are ready to show in Discord.</summary>
public sealed class Changelogs(IForgeClient forge, IGitHub github)
{
    public const int Longest = 1000;
    private const int MostVersions = 5;

    /// <summary>Null if there is none, or it cannot be read now.</summary>
    /// <param name="from">The version before, or null to get only the notes of <paramref name="to"/>.</param>
    /// <param name="to">Null for the newest one.</param>
    public async Task<string?> ReadAsync(InstalledMod mod, string? from, string? to, CancellationToken ct)
    {
        try
        {
            var text = mod.Source is { } source ? await FromGitHubAsync(source, to, ct)
                : UploadedMods.Contains(mod.ModId) ? "" : await FromForgeAsync(mod.ModId, from, to, ct);
            return text.Length == 0 ? null : CutLines(text);
        }
        catch (Exception e) when (e is ForgeUnavailableException or GitHubUnavailableException or ModRefusedException)
        {
            return null;
        }
    }

    private async Task<string> FromGitHubAsync(GitHubSource source, string? to, CancellationToken ct)
    {
        var release = await github.GetReleaseAsync(source.Owner, source.Repo, to is null || to != source.Version ? null : source.Tag, ct);
        var notes = NotesText.FromMarkdown(release.Notes ?? "");
        return notes.Length == 0 ? "" : $"**{ChatText.Plain((source with { Tag = release.Tag }).Version)}**\n{notes}";
    }

    private async Task<string> FromForgeAsync(int modId, string? from, string? to, CancellationToken ct)
    {
        var order = ModVersionOrder.Instance;
        var all = (await forge.GetNotesAsync(modId, ct)).OrderByDescending(notes => notes.Version, order)
            .SkipWhile(notes => to is not null && order.Compare(notes.Version, to) > 0).ToList();
        var wanted = all.TakeWhile((notes, at) => at == 0 || from is not null && order.Compare(notes.Version, from) > 0);
        return string.Join("\n", wanted.Take(MostVersions).Select(notes => (notes.Version, Text: notes.IsMarkdown ? NotesText.FromMarkdown(notes.Text) : NotesText.FromHtml(notes.Text)))
            .Where(notes => notes.Text.Length > 0).Select(notes => $"**{ChatText.Plain(notes.Version)}**\n{notes.Text}"));
    }

    // Whole lines, so that no formatting is cut in two.
    private static string CutLines(string text)
    {
        if (text.Length <= Longest) return text;
        var end = text.LastIndexOf('\n', Longest - 2);
        return end > 0 && text[..end].Contains('\n') ? text[..end] + "\n…" : ChatText.Cut(text, Longest);
    }
}
