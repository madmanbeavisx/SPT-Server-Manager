using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Manager.Core.Files;
using Manager.Core.GitHub;
using Manager.Core.Host;
using Manager.Core.Mods;
using Manager.Core.NarcoNet;
using Manager.Core.Packs;
using Manager.Core.Server;
using Manager.Core.Svm;
using Manager.Web.Chat;
using Manager.Web.Restarts;
using Microsoft.Net.Http.Headers;

namespace Manager.Web;

/// <summary>The routes. They only translate between HTTP and the services.</summary>
internal static class Endpoints
{
    private const int LongestSearch = 200;

    private sealed record LoginRequest(string? Password);
    private sealed record PlanRequest(string? Kind, int[]? ModIds);
    private sealed record GitHubRequest(string? Link);
    private sealed record ApplyRequest(Guid PlanId);

    private sealed record QueueRequest(Guid Id);

    private sealed record SaveRequest(string? Path, string? Text, string? Version);

    /// <param name="Version">Null for a new preset.</param>
    private sealed record SvmRequest(
        string? Name, string? Version, string? From, Dictionary<string, JsonElement>? Values, string? Notes, string? Text);

    private static readonly JsonSerializerOptions SvmFormat = new(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase) },
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    private sealed record SyncRequest(string? Version, string? Action, string? Mod, string? Value, string? List, string[]? Paths,
        string? Group, string? Name, bool FikaAdmins, string[]? Members);

    public static void MapManager(this IEndpointRouteBuilder app)
    {
        // The updater keeps a new version only if this is fine. See SptTrial.
        app.MapGet("/healthz", (SptTrial trial) =>
            trial.IsHealthy ? Results.Text("ok") : Results.Text("SPT does not run yet", statusCode: StatusCodes.Status503ServiceUnavailable));
        app.MapGet("/pack/{code}", SendPack);

        var api = app.MapGroup("/api");
        api.MapPost("/login", LoginAsync);
        api.MapPost("/logout", async (HttpContext context) => { await context.SignOutAdminAsync(); return Done(); });

        api.MapGet("/status", (IStatusReader status) => status.Read());
        api.MapGet("/log", (IServerProcess server) => new { lines = server.Log });

        api.MapGet("/usage", (UsageReader usage) => usage.Read());
        api.MapGet("/players", async (IOnlinePlayers online, CancellationToken ct) => new { players = await online.ReadAsync(ct) });
        api.MapGet("/panel", (IPanelUpdates panel) => panel.GetAsync());
        api.MapGet("/versions", (IVersionNews versions, CancellationToken ct) => versions.ReadAsync(ct));
        api.MapPost("/panel/update", (IPanelUpdates panel) => { panel.Begin(); return Begun(); });

        api.MapPost("/spt/update", (SptUpdates spt) => { spt.Begin(); return Begun(); });

        api.MapPost("/server/start", async (IServerControl server) => { await server.StartAsync(); return Done(); });
        api.MapPost("/server/stop", async (IServerControl server) => { await server.StopAsync(); return Done(); });
        api.MapPost("/server/restart", async (IServerControl server) => { await server.RestartAsync(); return Done(); });

        api.MapGet("/mods", (IInstalledList list) => list.GetAsync());
        api.MapPost("/updates/check", async (IUpdateChecker updates, IModStore store) => { await updates.CheckNowAsync(store.Load()); return Done(); });
        api.MapGet("/search", SearchAsync);
        api.MapPost("/plan", PlanAsync);
        api.MapPost("/upload", async (string? name, HttpRequest request, IModChanges changes, CancellationToken ct) =>
            Planned(await changes.PlanUploadAsync(name, request.Body, ct)));
        api.MapPost("/github", async (GitHubRequest request, IModChanges changes, CancellationToken ct) =>
            await changes.PlanGitHubAsync(request.Link, ct) is var answer && answer.Plan is { } plan ? Planned(plan) : Results.Ok(new
            {
                choices = answer.Choices.Select(c => new { name = c.File.Name, size = c.File.Size, link = c.Source.Link }),
            }));
        api.MapPost("/apply", (ApplyRequest request, IModChanges changes) => { changes.Apply(request.PlanId); return Begun(); });

        api.MapGet("/queue", (ModQueue queue, IModStore store) => Queue(queue, store.Load()));
        api.MapPost("/queue/add", (ApplyRequest request, IModChanges changes) => { changes.Enqueue(request.PlanId); return Done(); });
        api.MapPost("/queue/remove", (QueueRequest request, IModChanges changes) => { changes.Dequeue(request.Id); return Done(); });
        api.MapPost("/queue/clear", (IModChanges changes) => { changes.Dequeue(null); return Done(); });
        api.MapPost("/queue/plan", async (IModChanges changes, CancellationToken ct) => Planned(await changes.PlanQueueAsync(ct)));

        api.MapGet("/files", (IFileEditing files) => new { groups = files.List() });
        api.MapGet("/files/text", (string? path, IFileEditing files, UserText text) => Text(files.Read(path ?? ""), text));
        api.MapPost("/files/save", async (SaveRequest request, IFileEditing files, UserText text) => Text(await files.SaveAsync(
            request.Path ?? "", request.Text ?? throw BadRequest("There is no text to save."), request.Version ?? ""), text));
        api.MapPost("/files/undo", async (SaveRequest request, IFileEditing files, UserText text) =>
            Text(await files.UndoAsync(request.Path ?? "", request.Version ?? ""), text));

        api.MapGet("/sync", (ISyncEditing sync, UserText text) => Sync(sync.Read(), text));
        api.MapGet("/sync/players", (IPlayerNames players) => players.All());
        api.MapGet("/sync/files", (string? path, ISyncEditing sync) => new { files = sync.Browse(path ?? "") });
        api.MapPost("/sync/change", async (SyncRequest request, ISyncEditing sync, UserText text) =>
            Sync(await sync.ChangeAsync(ChangeOf(request), request.Version ?? ""), text));
        api.MapPost("/sync/undo", async (SyncRequest request, ISyncEditing sync, UserText text) =>
            Sync(await sync.UndoAsync(request.Version ?? ""), text));

        api.MapGet("/svm", (ISvmEditing svm, SvmCatalogue catalogue) => svm.Find() is { } view
            ? Results.Json(new { installed = true, view.Version, madeFor = catalogue.Version, view.Active, view.Presets, view.Languages }, SvmFormat)
            : Results.Ok(new { installed = false }));
        api.MapGet("/svm/screen", async (string? language, ISvmEditing svm, CancellationToken ct) =>
            Results.Json(await svm.ScreenAsync(language ?? "", ct), SvmFormat));
        api.MapGet("/svm/preset", (string? name, ISvmEditing svm) => svm.Open(name ?? ""));
        api.MapGet("/svm/file", (string? name, ISvmEditing svm) =>
            Results.File(Encoding.UTF8.GetBytes(svm.Export(name ?? "")), "application/json", name + ".json"));
        api.MapPost("/svm/save", (SvmRequest request, ISvmEditing svm) => request.Version is { } version
            ? svm.SaveAsync(NameOf(request), version, request.Values ?? [], request.Notes ?? "")
            : svm.CreateAsync(NameOf(request), request.From, request.Values ?? [], request.Notes ?? ""));
        api.MapPost("/svm/import", (SvmRequest request, ISvmEditing svm) =>
            svm.ImportAsync(NameOf(request), request.Text ?? throw BadRequest("There is no preset in this file.")));
        api.MapPost("/svm/undo", (SvmRequest request, ISvmEditing svm) => svm.UndoAsync(NameOf(request), request.Version ?? ""));
        api.MapPost("/svm/use", async (SvmRequest request, ISvmEditing svm) => { await svm.UseAsync(request.Name); return Done(); });
        api.MapPost("/svm/delete", async (SvmRequest request, ISvmEditing svm) => { await svm.DeleteAsync(NameOf(request)); return Done(); });

        api.MapClientSettings();
        api.MapRestarts();
        api.MapChat();
        api.MapHeadless();

        api.MapPost("/fika/retry", (IModChanges changes) => { changes.RetryFika(); return Begun(); });
    }

    private static async Task<IResult> LoginAsync(LoginRequest request, HttpContext context, LoginGuard guard)
    {
        switch (guard.Try(context.Connection.RemoteIpAddress, request.Password))
        {
            case LoginResult.Right:
                await context.SignInAdminAsync();
                return Done();
            case LoginResult.Blocked:
                throw new RefusedException(StatusCodes.Status429TooManyRequests, "Too many wrong passwords. Wait a minute and try again.");
            default:
                throw new RefusedException(StatusCodes.Status401Unauthorized, "Wrong password.");
        }
    }

    private static async Task<IResult> SearchAsync(string? q, IModSearch search, CancellationToken ct)
    {
        var text = q?.Trim() ?? "";
        if (text.Length > LongestSearch) throw BadRequest("This search is too long.");
        return Results.Ok(new { results = text.Length == 0 ? [] : await search.SearchAsync(text, ct) });
    }

    private static async Task<IResult> PlanAsync(PlanRequest request, IModChanges changes, CancellationToken ct)
    {
        if (request is { Kind: "fix", ModIds: [var broken] }) return Planned(await changes.PlanRepairAsync(broken, ct));
        ChangeKind kind = request.Kind switch
        {
            "install" => ChangeKind.Install,
            "update" => ChangeKind.Update,
            "remove" => ChangeKind.Remove,
            _ => throw BadRequest("Choose install, update or remove."),
        };
        if (request.ModIds is not { Length: > 0 } modIds) throw BadRequest("Choose a mod.");
        if (kind != ChangeKind.Update && modIds.Length > 1) throw BadRequest("Choose one mod at a time.");

        return Planned(await changes.PlanAsync(kind, modIds, ct));
    }

    private static string NameOf(SvmRequest request) => request.Name ?? throw BadRequest("Choose a preset.");

    private static FileText Text(FileText file, UserText text) =>
        file.Trouble is null ? file : file with { Trouble = text.Clean(file.Trouble) };

    private static IResult Sync(SyncState state, UserText text) => Results.Ok(new
    {
        installed = state.Installed,
        trouble = state.Trouble is null ? null : text.Clean(state.Trouble),
        version = state.Version,
        canUndo = state.CanUndo,
        mods = state.View?.Mods.Select(mod => new
        {
            id = mod.Id,
            name = mod.Name,
            paths = mod.Paths,
            sending = mod.Sending?.ToString().ToLowerInvariant(),
            sendingLock = mod.SendingLock,
            headless = mod.Headless,
            headlessLock = mod.HeadlessLock,
            group = mod.Group,
        }),
        hasGroups = state.HasGroups,
        groups = state.View?.Groups.Select(group => new { name = group.Name, fikaAdmins = group.FikaAdmins, members = group.Members, only = group.Only }),
        send = state.View?.Send,
        never = state.View?.Never,
        headless = state.View?.Headless,
    });

    private static SyncChange ChangeOf(SyncRequest request) => request.Action switch
    {
        "sending" when request.Value == "group" => new SetSending(request.Mod ?? "", Sending.Everyone, request.Group ?? throw BadRequest("Choose a group.")),
        "add-group" => new AddGroup(request.Name ?? "", request.FikaAdmins, MembersOf(request)),
        "change-group" => new ChangeGroup(request.Name ?? "", request.FikaAdmins, MembersOf(request)),
        "remove-group" => new RemoveGroup(request.Name ?? ""),
        "sending" => new SetSending(request.Mod ?? "", request.Value switch
        {
            "everyone" => Sending.Everyone,
            "choice" => Sending.Choice,
            "never" => Sending.Never,
            _ => throw BadRequest("Choose who gets the mod."),
        }),
        "headless" => new SetHeadless(request.Mod ?? "", request.Value == "on"),
        "add" when request.Paths is { Length: > 0 and <= 200 } paths && paths.All(path => path is not null) => new AddPaths(ListOf(request), paths),
        "remove" when request.Paths is [{ } path] => new RemovePath(ListOf(request), path),
        _ => throw BadRequest("Choose what to change."),
    };

    private static string[] MembersOf(SyncRequest request)
    {
        var members = request.Members ?? [];
        return members.Length <= 1000 && members.All(member => member is not null) ? members : throw BadRequest("Choose who is in the group.");
    }

    private static SyncList ListOf(SyncRequest request) => request.List switch
    {
        "send" => SyncList.Send,
        "never" => SyncList.Never,
        "headless" => SyncList.Headless,
        _ => throw BadRequest("Choose a list."),
    };

    private static IResult Planned(ChangePlan plan) => Results.Ok(new
    {
        id = plan.Id,
        changes = plan.Changes.Select(c => new
        {
            kind = c.Kind.ToString().ToLowerInvariant(),
            name = c.Name,
            version = c.Upload is null || c.Source is not null ? c.Version?.Version : null, // An upload's own version is not known.
            adds = c.Upload?.Adds,
            neededBy = c.NeededBy,
        }),
        warnings = plan.Warnings,
        repairs = plan.Repairs?.Name,
        queueOnly = plan.QueueOnly,
        queued = plan.Entries is not null,
    });

    private static IResult Queue(ModQueue queue, IReadOnlyList<InstalledMod> installed) => Results.Ok(new
    {
        revision = queue.Revision, // First, so that a change meanwhile makes the page ask again.
        trouble = queue.Trouble,
        entries = queue.Pending().Select(e => new
        {
            id = e.Id,
            kind = e.Repairs ? "fix" : e.Kind.ToString().ToLowerInvariant(),
            name = e.Name,
            version = e.Archive is null || e.Source is not null ? e.Version : null, // An upload's own version is not known.
            from = e.Kind == ChangeKind.Update ? installed.FirstOrDefault(m => e.ModIds.Contains(m.ModId))?.Version : null,
            uploaded = e.Archive is not null && e.Source is null,
            gone = e.Archive is not null && queue.FileOf(e) is null,
            extras = e.Extras.Select(x => new { name = x.Name, version = x.Version, neededBy = x.NeededBy }),
        }),
    });

    // The link is all a player has, so it works without signing in.
    private static IResult SendPack(string code, IPlayerPack pack)
    {
        if (!pack.IsCode(code) || pack.OpenRead() is not { } file) return Results.NotFound();
        // Lets an interrupted download go on only if the pack is still the same one.
        var made = File.GetLastWriteTimeUtc(((FileStream)file).SafeFileHandle);
        return Results.File(file, "application/zip", "spt-player-pack.zip", made,
            new EntityTagHeaderValue($"\"{made.Ticks:x}-{file.Length:x}\""), enableRangeProcessing: true);
    }

    private static RefusedException BadRequest(string message) => new(StatusCodes.Status400BadRequest, message);

    private static IResult Done() => Results.Ok(new { });

    private static IResult Begun() => Results.Json(new { }, statusCode: StatusCodes.Status202Accepted);
}
