using System.Text;
using Manager.Core.ClientSettings;
using ServerSettings.Shared;
using FileRule = Manager.Core.NarcoNet.FileRule;

namespace Manager.Web;

/// <summary>The routes for the settings of client mods. They only translate between HTTP and the service.</summary>
internal static class ClientSettingsEndpoints
{
    private const int MostValues = 5000;

    private sealed record ValueRequest(string? Section, string? Key, string? Value);
    private sealed record ChoiceRequest(string? Section, string? Key, string? Choice, string? Menu);

    private sealed record SettingsRequest(string? Path, string? Version, string? Text, bool Send, ValueRequest?[]? Values,
        ChoiceRequest?[]? Choices, string? Section, string? Key, Guid Id,
        string? Group, string? Menu, string? File);

    public static void MapClientSettings(this IEndpointRouteBuilder api)
    {
        var group = api.MapGroup("/client-settings");
        group.MapGet("", (IClientSettingsEditing settings, UserText text) =>
            settings.List() is var view && view.Warning is null ? view : view with { Warning = text.Clean(view.Warning!) });
        group.MapGet("/file", (string? path, string? group, IClientSettingsEditing settings) =>
            Described(settings, settings.Read(path ?? ""), group is null ? null : settings.Group(group), null));
        group.MapGet("/download", (string? path, IClientSettingsEditing settings) => settings.Read(path ?? "") is var file
            ? Results.File(Encoding.UTF8.GetBytes(file.Text), "application/octet-stream", file.Path[(file.Path.LastIndexOf('/') + 1)..]) : null);

        group.MapPost("/upload", (string? name, string? folder, Guid? id, HttpRequest request, IClientSettingsEditing settings, CancellationToken ct) =>
            settings.LookAsync(request.Body, name ?? throw BadRequest("This file has no name."), folder, id, ct));
        group.MapPost("/upload/apply", async (SettingsRequest request, IClientSettingsEditing settings, UserText text) =>
            Trouble(await settings.TakeAsync(request.Id), text));

        group.MapPost("/preview", (SettingsRequest request, IClientSettingsEditing settings) =>
        {
            var seen = settings.Preview(request.Path ?? "", TextOf(request), ValuesOf(request));
            return Results.Ok(new { text = seen.Text, settings = SettingsOf(new(request.Path ?? "", seen.Text, "", false, false, [], false), null), mistakes = seen.Mistakes });
        });
        group.MapPost("/save", async (SettingsRequest request, IClientSettingsEditing settings, UserText text) => Described(settings, request.Group, await settings.SaveAsync(
            request.Path ?? "", request.Version ?? "", ChangeOf(request)), text));
        group.MapPost("/again", async (SettingsRequest request, IClientSettingsEditing settings, UserText text) => Described(settings, request.Group, await settings.AgainAsync(
            request.Path ?? "", request.Version ?? "", request.Section, request.Key, request.Group), text));
        group.MapPost("/undo", async (SettingsRequest request, IClientSettingsEditing settings, UserText text) =>
            Described(settings, request.Group, await settings.UndoAsync(request.Path ?? "", request.Version ?? ""), text));
        group.MapPost("/remove", async (SettingsRequest request, IClientSettingsEditing settings, UserText text) =>
            Trouble(await settings.RemoveAsync(request.Path ?? "", request.Version ?? ""), text));
        group.MapPost("/replace-handwritten", async (IClientSettingsEditing settings, UserText text) =>
            await settings.ReplaceHandWrittenAsync() is var done
                ? Results.Ok(new { kept = done.Kept, trouble = done.Trouble is null ? null : text.Clean(done.Trouble) }) : null);
    }

    private static string TextOf(SettingsRequest request) => request.Text ?? throw BadRequest("There is no text to save.");

    private static List<SettingValue> ValuesOf(SettingsRequest request) => Checked(request.Values).Select(value =>
        value is { Section: { } section, Key: { } key, Value: { } text } ? new SettingValue(section, key, text) : throw BadRequest("Choose a setting.")).ToList();

    private static SettingsChange ChangeOf(SettingsRequest request) => new(TextOf(request), ValuesOf(request),
        Checked(request.Choices).Select(choice => choice is { Section: { } section, Key: { } key }
            ? new ChosenSetting(section, key, ChoiceOf(choice.Choice, request.Group is not null), MenuOf(choice.Menu))
            : throw BadRequest("Choose a setting.")).ToList(),
        request.Send, MenuOf(request.Menu), FileOf(request.File), request.Group);

    private static Choice? ChoiceOf(string? choice, bool forGroup) => choice switch
    {
        Same when forGroup => null,
        "own" => Choice.Own,
        "start" => Choice.Start,
        "must" => Choice.Must,
        _ => throw BadRequest("Choose what players get."),
    };

    private static MenuChange MenuOf(string? menu) => menu switch
    {
        null => default,
        Automatic or Same => new(true),
        "shown" => new(true, MenuChoice.Shown),
        "greyed" => new(true, MenuChoice.Greyed),
        "hidden" => new(true, MenuChoice.Hidden),
        _ => throw BadRequest("Choose what F12 shows."),
    };

    private static FileRule? FileOf(string? file) => file switch
    {
        null or Same => null,
        "own" => FileRule.Own,
        "once" => FileRule.Once,
        "always" => FileRule.Always,
        _ => throw BadRequest("Choose how players get the file."),
    };

    private static T[] Checked<T>(T[]? items) => items is { Length: > MostValues } ? throw BadRequest("These are too many settings.") : items ?? [];

    private static IResult Trouble(string? trouble, UserText text) => Results.Ok(new { trouble = trouble is null ? null : text.Clean(trouble) });

    // After a change the page stays on the group it was on, unless that is the one that was forgotten.
    private static IResult Described(IClientSettingsEditing settings, string? group, (ClientFileState File, string? Trouble) done, UserText text) =>
        Described(settings, done.File, settings.Groups().FirstOrDefault(known => known.Equals(group, StringComparison.OrdinalIgnoreCase)),
            done.Trouble is null ? null : text.Clean(done.Trouble));

    private static IResult Described(IClientSettingsEditing settings, ClientFileState file, string? group, string? trouble)
    {
        var there = new CfgText(file.Whole ? "" : file.Text).Entries.Select(e => (e.Section, e.Key)).ToHashSet();
        var part = group is null ? null : file.For(group);
        var chosen = group is null ? file.Choices.Where(c => c.Choice != Choice.Own || c.Menu is not null).Select(c => (c.Section, c.Key, Choice: NameOf(c.Choice), Menu: NameOf(c.Menu)))
            : (part?.Settings ?? []).Select(s => (s.Section, s.Key, Choice: NameOf(s.Choice), Menu: NameOf(s.Menu, Same)));
        return Results.Ok(new
        {
            path = file.Path,
            group,
            text = file.Text,
            version = file.Version,
            whole = file.Whole,
            send = file.Send,
            menu = group is null ? NameOf(file.Menu) : NameOf(part?.Menu, Same),
            file = group is null ? NameOf(file.File) : NameOf(part?.File),
            everyone = group is null ? null : new { menu = NameOf(file.Menu), file = NameOf(file.File) },
            canUndo = file.CanUndo,
            trouble,
            settings = file.Whole ? [] : SettingsOf(file, group),
            gone = chosen.Where(c => !there.Contains((c.Section, c.Key))).Select(c => new { section = c.Section, key = c.Key, choice = c.Choice, menu = c.Menu }),
            goneGroups = file.Groups?.Keys.Except(settings.Groups(), StringComparer.OrdinalIgnoreCase) ?? [],
        });
    }

    /// <param name="group">What is different for it is shown, or null.</param>
    private static object[] SettingsOf(ClientFileState file, string? group)
    {
        var known = file.Choices.ToDictionary(c => (c.Section, c.Key));
        var own = (group is null ? null : file.For(group))?.Settings.ToDictionary(s => (s.Section, s.Key)) ?? [];
        return [.. new CfgText(file.Text).Entries.Select(entry =>
        {
            var choice = known.GetValueOrDefault((entry.Section, entry.Key));
            var different = own.GetValueOrDefault((entry.Section, entry.Key));
            var (forEveryone, menu) = (NameOf(choice?.Choice ?? Choice.Own), NameOf(choice?.Menu));
            return new
            {
                section = entry.Section,
                key = entry.Key,
                value = different?.Value ?? entry.Value,
                description = entry.Description,
                type = entry.Type,
                @default = entry.Default,
                choices = entry.Choices,
                several = entry.Several,
                min = entry.Min,
                max = entry.Max,
                choice = group is null ? forEveryone : NameOf(different?.Choice),
                menu = group is null ? menu : NameOf(different?.Menu, Same),
                round = (group is null ? choice?.Round : different?.Round) ?? 1,
                personal = SettingSuggestion.PersonalBecause(entry),
                everyone = group is null ? null : new { value = entry.Value, choice = forEveryone, menu },
            };
        })];
    }

    private const string Same = "same", Automatic = "auto";

    private static string NameOf(Choice? choice) => choice?.ToString().ToLowerInvariant() ?? Same;

    private static string NameOf(FileRule? file) => file?.ToString().ToLowerInvariant() ?? Same;

    private static string NameOf(MenuChoice? menu, string none = Automatic) => menu?.ToString().ToLowerInvariant() ?? none;

    private static RefusedException BadRequest(string message) => new(StatusCodes.Status400BadRequest, message);
}
