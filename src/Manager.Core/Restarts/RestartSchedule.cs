namespace Manager.Core.Restarts;

/// <summary>When SPT restarts by itself.</summary>
/// <param name="Zone">The time zone that <paramref name="Time"/> is in, such as Europe/Berlin.</param>
/// <param name="RaidWaitMinutes">How long a restart waits for a raid to end. It also counts for one that somebody asks for.</param>
/// <param name="WithQueue">Whether the queued mod changes are made with it.</param>
public sealed record RestartSchedule(
    bool Enabled, IReadOnlyList<DayOfWeek> Days, TimeOnly Time, string Zone, int RaidWaitMinutes, bool WithQueue)
{
    public const int LongestWait = 240;

    public static readonly RestartSchedule None = new(false, Enum.GetValues<DayOfWeek>(), new TimeOnly(5, 0), "UTC", 60, false);

    /// <summary>What is wrong with it, for the user, or null.</summary>
    public string? Problem =>
        !TimeZoneInfo.TryFindSystemTimeZoneById(Zone, out _) ? "This time zone is not known. Write it like Europe/Berlin or America/New_York."
        : Enabled && Days.Count == 0 ? "Choose at least one day."
        : Days.Any(day => !Enum.IsDefined(day)) ? "Choose days of the week."
        : RaidWaitMinutes is < 0 or > LongestWait ? $"A restart can wait 0 to {LongestWait} minutes for a raid."
        : null;

    /// <summary>The first restart after this moment, or null if there is none.</summary>
    public DateTimeOffset? NextAfter(DateTimeOffset after)
    {
        if (!Enabled || !TimeZoneInfo.TryFindSystemTimeZoneById(Zone, out var zone)) return null;
        var today = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(after, zone).DateTime);
        return Enumerable.Range(0, 8).Select(today.AddDays).Where(day => Days.Contains(day.DayOfWeek))
            .Select(day => Moment(day.ToDateTime(Time), zone)).Where(moment => moment > after).Select(moment => (DateTimeOffset?)moment).FirstOrDefault();
    }

    private static DateTimeOffset Moment(DateTime local, TimeZoneInfo zone)
    {
        // Summer time skips an hour in spring: then it is as long after midnight as on other days.
        if (zone.IsInvalidTime(local)) return new DateTimeOffset(local, zone.GetUtcOffset(local.AddDays(-1))).ToUniversalTime();
        // And it repeats one in autumn: the first one counts.
        var offset = zone.IsAmbiguousTime(local) ? zone.GetAmbiguousTimeOffsets(local).Max() : zone.GetUtcOffset(local);
        return new DateTimeOffset(local, offset).ToUniversalTime();
    }
}
