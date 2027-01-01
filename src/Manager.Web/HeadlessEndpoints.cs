using Manager.Core.Headless;

namespace Manager.Web;

/// <summary>The routes for headless clients. They only translate between HTTP and the service.</summary>
internal static class HeadlessEndpoints
{
    private sealed record GameRequest(string? GameFolder, string? Folder);
    private sealed record IdRequest(Guid Id);
    private sealed record WideRequest(int Raids, bool Level);
    private sealed record SkipRequest(int[]? Ids);

    private sealed record ClientRequest(Guid? Id, string? Name, string? Place, int? Port, string? Address, bool StartWithSpt,
        int? UpdateRate, bool BotSleeping, int? CleanMinutes);

    public static void MapHeadless(this IEndpointRouteBuilder api)
    {
        var group = api.MapGroup("/headless");
        group.MapGet("", (IHeadlessControl control, UserText text) => Page(control, text));
        group.MapGet("/log", (Guid id, IHeadlessControl control) => new { lines = control.Log(id) });
        group.MapPost("/game", (GameRequest request, IHeadlessControl control, UserText text) =>
        {
            control.SetGame(request.GameFolder ?? "", request.Folder ?? "");
            return Page(control, text);
        });
        Change<ClientRequest>("/create", (request, control) => control.CreateAsync(SettingsOf(request)));
        Change<ClientRequest>("/change", (request, control) => control.ChangeAsync(request.Id ?? Guid.Empty, SettingsOf(request)));
        Change<IdRequest>("/start", (request, control) => control.StartAsync(request.Id));
        Change<IdRequest>("/stop", (request, control) => control.StopAsync(request.Id));
        Change<IdRequest>("/remove", (request, control) => control.RemoveAsync(request.Id));
        Change<WideRequest>("/wide", (request, control) => control.SetWideAsync(new FikaWide(request.Raids, request.Level)));
        Change<SkipRequest>("/skip", (request, control) => control.SetSkippedAsync(request.Ids ?? []));

        void Change<T>(string path, Func<T, IHeadlessControl, Task> change) => group.MapPost(path, async (T request, IHeadlessControl control, UserText text) =>
        {
            await change(request, control);
            return Page(control, text);
        });
    }

    private static HeadlessSettings SettingsOf(ClientRequest request) => new(
        request.Name ?? "", request.Place switch
        {
            "windows" => HeadlessPlaceKind.Windows,
            "docker" => HeadlessPlaceKind.Docker,
            _ => throw new RefusedException(StatusCodes.Status400BadRequest, "Choose where the headless client runs."),
        },
        request.Port ?? 0, request.Address ?? "", request.StartWithSpt, request.UpdateRate ?? HeadlessRules.UsualRate,
        request.BotSleeping, request.CleanMinutes ?? HeadlessRules.UsualCleaning);

    private static IResult Page(IHeadlessControl control, UserText text)
    {
        var page = control.Read();
        return Results.Ok(new
        {
            whyNot = page.WhyNot,
            folder = page.Folder,
            gameFolder = page.GameFolder,
            copy = page.Copy,
            address = page.Address,
            nextPort = page.NextPort,
            freeMemory = page.FreeMemory,
            wide = page.Wide is { } wide ? new { raids = wide.RaidsBeforeRestart, level = wide.LevelFollowsPlayers } : null,
            mods = page.Mods,
            clients = page.Clients.Select(client => new
            {
                id = client.Id,
                name = client.Settings.Name,
                place = Camel(client.Settings.Place),
                port = client.Settings.Port,
                address = client.Settings.Address,
                startWithSpt = client.Settings.StartWithSpt,
                updateRate = client.Settings.UpdateRate,
                botSleeping = client.Settings.BotSleeping,
                cleanMinutes = client.Settings.CleanMinutes,
                state = Camel(client.View.State),
                players = client.View.Players,
                reason = client.View.Reason is { } reason ? text.Clean(reason) : null,
                since = client.View.Since,
                raid = client.Raid,
            }),
        });
    }

    private static string Camel(Enum value) => System.Text.Json.JsonNamingPolicy.CamelCase.ConvertName(value.ToString());
}
