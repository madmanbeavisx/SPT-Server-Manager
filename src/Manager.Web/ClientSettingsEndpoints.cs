using System.Text;
using Manager.Core.ClientSettings;
using ServerSettings.Shared;

namespace Manager.Web;

/// <summary>The routes for the settings of client mods. They only translate between HTTP and the service.</summary>
internal static class ClientSettingsEndpoints
{
    private const int MostValues = 5000;

    private sealed record ValueRequest(string? Section, string? Key, string? Value);
    private sealed record ChoiceRequest(string? Section, string? Key, string? Choice);

    private sealed record SettingsRequest(string? Path, string? Version, string? Text, bool Send, ValueRequest?[]? Values,
        ChoiceRequest?[]? Choices, string? Section, string? Key, Guid Id);

    public static void MapClientSettings(this IEndpointRouteBuilder api)
    {
        var group = api.MapGroup("/client-settings");
        group.MapGet("", (IClientSettingsEditing settings, UserText text) =>
            settings.List() is var view && view.Warning is null ? view : view with { Warning = text.Clean(view.Warning!) });
        group.MapGet("/file", (string? path, IClientSettingsEditing settings) => Described(settings.Read(path ?? ""), null));
        group.MapGet("/download", (string? path, IClientSettingsEditing settings) => settings.Read(path ?? "") is var file
            ? Results.File(Encoding.UTF8.GetBytes(file.Text), "application/octet-stream", file.Path[(file.Path.LastIndexOf('/') + 1)..]) : null);

        group.MapPost("/upload", (string? name, string? folder, Guid? id, HttpRequest request, IClientSettingsEditing settings, CancellationToken ct) =>
            settings.LookAsync(request.Body, name ?? throw BadRequest("This file has no name."), folder, id, ct));
        group.MapPost("/upload/apply", async (SettingsRequest request, IClientSettingsEditing settings, UserText text) =>
            Trouble(await settings.TakeAsync(request.Id), text));

        group.MapPost("/preview", (SettingsRequest request, IClientSettingsEditing settings) =>
        {
            var seen = settings.Preview(request.Path ?? "", TextOf(request), ValuesOf(request));
            return Results.Ok(new { text = seen.Text, settings = SettingsOf(seen.Text, []), mistakes = seen.Mistakes });
        });
        group.MapPost("/save", async (SettingsRequest request, IClientSettingsEditing settings, UserText text) => Described(await settings.SaveAsync(
            request.Path ?? "", request.Version ?? "", new(TextOf(request), ValuesOf(request), ChoicesOf(request), request.Send)), text));
        group.MapPost("/again", async (SettingsRequest request, IClientSettingsEditing settings, UserText text) => Described(await settings.AgainAsync(
            request.Path ?? "", request.Version ?? "", request.Section ?? "", request.Key ?? ""), text));
        group.MapPost("/undo", async (SettingsRequest request, IClientSettingsEditing settings, UserText text) =>
            Described(await settings.UndoAsync(request.Path ?? "", request.Version ?? ""), text));
        group.MapPost("/remove", async (SettingsRequest request, IClientSettingsEditing settings, UserText text) =>
            Trouble(await settings.RemoveAsync(request.Path ?? "", request.Version ?? ""), text));
    }

    private static string TextOf(SettingsRequest request) => request.Text ?? throw BadRequest("There is no text to save.");

    private static List<SettingValue> ValuesOf(SettingsRequest request) => Checked(request.Values).Select(value =>
        value is { Section: { } section, Key: { } key, Value: { } text } ? new SettingValue(section, key, text) : throw BadRequest("Choose a setting.")).ToList();

    private static List<SettingChoice> ChoicesOf(SettingsRequest request) => Checked(request.Choices).Select(choice =>
        choice is { Section: { } section, Key: { } key } ? new SettingChoice(section, key, choice.Choice switch
        {
            "own" => Choice.Own,
            "start" => Choice.Start,
            "must" => Choice.Must,
            _ => throw BadRequest("Choose what players get."),
        }, 0) : throw BadRequest("Choose a setting.")).ToList();

    private static T[] Checked<T>(T[]? items) => items is { Length: > MostValues } ? throw BadRequest("These are too many settings.") : items ?? [];

    private static IResult Trouble(string? trouble, UserText text) => Results.Ok(new { trouble = trouble is null ? null : text.Clean(trouble) });

    private static IResult Described((ClientFileState File, string? Trouble) done, UserText text) =>
        Described(done.File, done.Trouble is null ? null : text.Clean(done.Trouble));

    private static IResult Described(ClientFileState file, string? trouble)
    {
        var entries = file.Whole ? [] : SettingsOf(file.Text, file.Choices);
        var there = new CfgText(file.Whole ? "" : file.Text).Entries.Select(e => (e.Section, e.Key)).ToHashSet();
        return Results.Ok(new
        {
            path = file.Path,
            text = file.Text,
            version = file.Version,
            whole = file.Whole,
            send = file.Send,
            canUndo = file.CanUndo,
            trouble,
            settings = entries,
            gone = file.Choices.Where(c => c.Choice != Choice.Own && !there.Contains((c.Section, c.Key)))
                .Select(c => new { section = c.Section, key = c.Key, choice = NameOf(c.Choice) }),
        });
    }

    private static object[] SettingsOf(string text, IReadOnlyList<SettingChoice> choices)
    {
        var known = choices.ToDictionary(c => (c.Section, c.Key));
        return [.. new CfgText(text).Entries.Select(entry =>
        {
            var choice = known.GetValueOrDefault((entry.Section, entry.Key));
            return new
            {
                section = entry.Section,
                key = entry.Key,
                value = entry.Value,
                description = entry.Description,
                type = entry.Type,
                @default = entry.Default,
                choices = entry.Choices,
                several = entry.Several,
                min = entry.Min,
                max = entry.Max,
                choice = NameOf(choice?.Choice ?? Choice.Own),
                round = choice?.Round ?? 1,
            };
        })];
    }

    private static string NameOf(Choice choice) => choice.ToString().ToLowerInvariant();

    private static RefusedException BadRequest(string message) => new(StatusCodes.Status400BadRequest, message);
}
