using Manager.Core;
using Manager.Core.Restarts;

namespace Manager.Tests;

public sealed class RestartTests : IDisposable
{
    private static readonly DayOfWeek[] EveryDay = Enum.GetValues<DayOfWeek>();
    private static readonly RestartSchedule Daily = new(true, EveryDay, new TimeOnly(5, 0), "UTC", 60, false);

    private readonly string _temp = Directory.CreateTempSubdirectory("restart-tests-").FullName;
    private readonly RestartPlanner _planner = new();
    private DateTimeOffset _now = At("2027-01-01 04:00");
    private bool _spt = true;
    private bool? _raid = false;

    public void Dispose() => Directory.Delete(_temp, true);

    private static DateTimeOffset At(string utc) => DateTimeOffset.Parse(utc + "Z");

    private RestartStep? Tick(double minutes = 0)
    {
        _now += TimeSpan.FromMinutes(minutes);
        return _planner.Tick(_now, _raid, _spt);
    }

    /// <summary>Everything that happens until then, looking every five seconds.</summary>
    private List<(string Time, RestartStep Step)> Until(string utc)
    {
        var steps = new List<(string, RestartStep)>();
        for (; _now < At(utc); _now += TimeSpan.FromSeconds(5))
            if (_planner.Tick(_now, _raid, _spt) is { } step)
            {
                steps.Add((_now.ToString("HH:mm"), step));
                if (step.Kind == RestartStepKind.Restart) _planner.Done(_now);
            }
        return steps;
    }

    private static RestartStep Warn(int minutes) => new(RestartStepKind.Warn, minutes);
    private static readonly RestartStep Now = new(RestartStepKind.Restart, 0);

    // ---- When ----

    [Theory]
    [InlineData("UTC", "2027-01-01 04:00", "2027-01-01 05:00")]
    [InlineData("UTC", "2027-01-01 05:00", "2027-01-02 05:00")]
    [InlineData("America/New_York", "2027-01-01 04:00", "2027-01-01 10:00")]
    [InlineData("Asia/Tokyo", "2027-01-01 21:00", "2027-01-02 20:00")]
    public void The_next_time_is_in_the_chosen_zone(string zone, string after, string next) =>
        Assert.Equal(At(next), (Daily with { Zone = zone }).NextAfter(At(after)));

    [Fact]
    public void Only_the_chosen_days_count() // 1 January 2027 is a Friday.
    {
        Assert.Equal(At("2027-01-04 05:00"), (Daily with { Days = [DayOfWeek.Monday] }).NextAfter(At("2027-01-01 06:00")));
        Assert.Null((Daily with { Days = [] }).NextAfter(_now));
        Assert.Null((Daily with { Enabled = false }).NextAfter(_now));
    }

    [Fact]
    public void An_hour_that_summer_time_skips_is_made_up_for()
    {
        // In Berlin 02:30 does not exist on 28 March 2027; the clock goes from 02:00 to 03:00.
        var night = Daily with { Zone = "Europe/Berlin", Time = new TimeOnly(2, 30) };
        Assert.Equal(At("2027-03-28 01:30"), night.NextAfter(At("2027-03-27 12:00")));
        Assert.Equal(At("2027-03-29 00:30"), night.NextAfter(At("2027-03-28 01:30")));
    }

    [Fact]
    public void An_hour_that_comes_twice_is_used_once()
    {
        // 02:30 comes at 00:30 and 01:30 UTC on 31 October 2027.
        var night = Daily with { Zone = "Europe/Berlin", Time = new TimeOnly(2, 30) };
        Assert.Equal(At("2027-10-31 00:30"), night.NextAfter(At("2027-10-30 12:00")));
        Assert.Equal(At("2027-11-01 01:30"), night.NextAfter(At("2027-10-31 00:30")));
    }

    [Fact]
    public void What_makes_no_sense_is_refused()
    {
        Assert.Null(Daily.Problem);
        Assert.NotNull((Daily with { Zone = "Nowhere/City" }).Problem);
        Assert.NotNull((Daily with { Days = [] }).Problem);
        Assert.NotNull((Daily with { RaidWaitMinutes = 241 }).Problem);
        Assert.NotNull((Daily with { RaidWaitMinutes = -1 }).Problem);
        Assert.Null((Daily with { Days = [], Enabled = false }).Problem);
    }

    // ---- The countdown ----

    [Fact]
    public void A_scheduled_restart_warns_three_times_and_comes_every_day()
    {
        _planner.Use(Daily, _now);
        Assert.Equal([("04:30", Warn(30)), ("04:50", Warn(10)), ("04:59", Warn(1)), ("05:00", Now)], Until("2027-01-02 04:00"));
        Assert.Equal(4, Until("2027-01-03 04:00").Count);
    }

    [Fact]
    public void It_waits_for_a_raid_and_then_warns_once_more()
    {
        _planner.Use(Daily, _now);
        _raid = true;
        Assert.Equal(new RestartStep(RestartStepKind.Waits, 60), Until("2027-01-01 05:20")[^1].Step);
        Assert.True(_planner.View!.Waits);
        _raid = false;
        Assert.Equal([("05:20", Warn(1)), ("05:21", Now)], Until("2027-01-01 06:00"));
    }

    [Fact]
    public void It_does_not_wait_for_ever()
    {
        _planner.Use(Daily with { RaidWaitMinutes = 20 }, _now);
        _raid = true;
        Assert.Equal([("05:00", new RestartStep(RestartStepKind.Waits, 20)), ("05:20", Warn(1)), ("05:21", Now)], Until("2027-01-01 06:00")[^3..]);
    }

    [Fact]
    public void It_does_not_wait_at_all_if_that_is_chosen()
    {
        _planner.Use(Daily with { RaidWaitMinutes = 0 }, _now);
        _raid = true;
        Assert.Equal(("05:00", Now), Until("2027-01-01 06:00")[^1]);
    }

    [Fact]
    public void When_raids_are_not_known_there_may_be_one()
    {
        _planner.Use(Daily, _now);
        _raid = null;
        Assert.Equal(RestartStepKind.Waits, Until("2027-01-01 05:10")[^1].Step.Kind);
    }

    [Fact]
    public void A_server_that_is_stopped_stays_stopped()
    {
        _planner.Use(Daily, _now);
        _spt = false;
        Assert.Empty(Until("2027-01-01 06:00"));
        Assert.Equal(At("2027-01-02 05:00"), _planner.View!.At);
    }

    [Fact]
    public void A_time_that_was_slept_through_is_skipped()
    {
        _planner.Use(Daily, _now);
        Assert.Null(Tick(180));
        Assert.Equal(At("2027-01-02 05:00"), _planner.View!.At);
    }

    [Fact]
    public void A_panel_that_starts_late_says_how_long_is_left()
    {
        _now = At("2027-01-01 04:43");
        _planner.Use(Daily, _now);
        Assert.Equal([("04:43", Warn(17)), ("04:50", Warn(10)), ("04:59", Warn(1)), ("05:00", Now)], Until("2027-01-01 06:00"));
    }

    [Fact]
    public void Somebody_can_ask_for_one()
    {
        Assert.True(_planner.Begin(5, "Alex", _now));
        Assert.False(_planner.Begin(5, "Sam", _now));
        Assert.Equal(new RestartView(_now.AddMinutes(5), "Alex", false, true), _planner.View);
        Assert.Equal([("04:00", Warn(5)), ("04:04", Warn(1)), ("04:05", Now)], Until("2027-01-01 04:30"));
        Assert.Null(_planner.View);
    }

    [Fact]
    public void Restarting_shortly_before_the_schedule_counts_for_it()
    {
        _now = At("2027-01-01 04:25");
        _planner.Use(Daily, _now);
        _planner.Begin(10, "Alex", _now);
        Assert.Equal(("04:35", Now), Until("2027-01-02 04:00")[^1]);
    }

    [Fact]
    public void Canceling_skips_only_this_one()
    {
        _planner.Use(Daily, _now);
        Assert.False(_planner.Cancel()); // Nothing counts down yet.
        Until("2027-01-01 04:55");
        Assert.True(_planner.Cancel());
        Assert.Empty(Until("2027-01-02 04:00"));
        Assert.Equal(4, Until("2027-01-02 06:00").Count);
    }

    [Fact]
    public void A_new_schedule_replaces_the_countdown_of_the_old_one()
    {
        _planner.Use(Daily, _now);
        Until("2027-01-01 04:55");
        _planner.Use(Daily with { Time = new TimeOnly(8, 0) }, _now);
        Assert.Equal(At("2027-01-01 08:00"), _planner.View!.At);
        Assert.Empty(Until("2027-01-01 07:30"));
    }

    [Fact]
    public void It_tries_again_until_it_works_or_gives_up()
    {
        _planner.Begin(1, null, _now);
        Tick();
        Assert.Equal(Now, Tick(1));
        Assert.Equal(Now, Tick(1));
        Assert.Equal(RestartStepKind.GivesUp, Tick(10)!.Kind);
        Assert.Null(Tick(1));
    }

    // ---- What is kept ----

    [Fact]
    public void The_schedule_is_kept()
    {
        var store = new RestartStore(new ManagerPaths(Path.Combine(_temp, "spt"), Path.Combine(_temp, "data")));
        Assert.False(store.Load().Enabled);
        var mine = Daily with { Days = [DayOfWeek.Monday, DayOfWeek.Friday], Zone = "America/New_York" };
        store.Save(mine);
        var read = store.Load();
        Assert.Equal(mine.Days, read.Days);
        Assert.Equal(mine, read with { Days = mine.Days });
        File.WriteAllText(Path.Combine(_temp, "data", "restarts.json"), "{");
        Assert.Throws<InvalidDataException>(store.Load);
    }
}
