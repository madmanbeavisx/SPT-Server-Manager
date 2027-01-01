using System.Globalization;
using Manager.Core.Restarts;

namespace Manager.Web.Restarts;

/// <summary>The routes for planned restarts. They only translate between HTTP and the service.</summary>
internal static class RestartEndpoints
{
    public const string Panel = "the panel";

    private sealed record ScheduleRequest(bool Enabled, int[]? Days, string? Time, string? Zone, int? RaidWait, bool WithQueue);
    private sealed record BeginRequest(int Minutes);

    public static void MapRestarts(this IEndpointRouteBuilder api)
    {
        var group = api.MapGroup("/restarts");
        group.MapGet("", (IRestarts restarts) => Page(restarts));
        group.MapPost("/save", (ScheduleRequest request, IRestarts restarts) =>
        {
            restarts.Save(new RestartSchedule(request.Enabled, (request.Days ?? []).Distinct().Order().Select(day => (DayOfWeek)day).ToList(),
                TimeOnly.TryParseExact(request.Time, "HH:mm", CultureInfo.InvariantCulture, DateTimeStyles.None, out var time) ? time
                    : throw new RefusedException(StatusCodes.Status400BadRequest, "Choose a time."),
                request.Zone?.Trim() ?? "", request.RaidWait ?? RestartSchedule.None.RaidWaitMinutes, request.WithQueue));
            return Page(restarts);
        });
        group.MapPost("/begin", (BeginRequest request, IRestarts restarts) => { restarts.Begin(request.Minutes, Panel); return Page(restarts); });
        group.MapPost("/cancel", (IRestarts restarts) => { restarts.Cancel(Panel); return Page(restarts); });
    }

    private static object Page(IRestarts restarts) => new
    {
        enabled = restarts.Schedule.Enabled,
        days = restarts.Schedule.Days.Select(day => (int)day),
        time = restarts.Schedule.Time.ToString("HH:mm", CultureInfo.InvariantCulture),
        zone = restarts.Schedule.Zone,
        raidWait = restarts.Schedule.RaidWaitMinutes,
        withQueue = restarts.Schedule.WithQueue,
        next = restarts.Next is { } next ? new { at = next.At, by = next.By, waits = next.Waits, counting = next.Counting } : null,
    };
}
