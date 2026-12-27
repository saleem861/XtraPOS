using XtraPOS.Api.Attendance;
using Xunit;

namespace XtraPOS.Api.Tests;

public sealed class AttendanceDisciplineTests
{
    private static readonly TimeZoneInfo Zone = TimeZoneInfo.CreateCustomTimeZone("test", TimeSpan.FromHours(2), "test", "test");
    // الأربعاء 23 ديسمبر 2026، والجمعة 18.
    private static readonly DateTime Now = new(2026, 12, 23, 12, 0, 0, DateTimeKind.Utc);
    private static readonly DateOnly Day = new(2026, 12, 22);
    private static readonly Guid Employee = Guid.NewGuid();

    private static AttendanceSettings Settings(params (string Key, string? Value)[] on) => new(on.ToDictionary(entry => entry.Key, entry => new AttendanceSettingValue(true, entry.Value)));

    /// <summary>أوقات بتوقيت المحل. ما بعد 24 = اليوم التالي.</summary>
    private static AttendancePeriod Period(DateOnly day, double inHour, double? outHour) => new()
    {
        EmployeeId = Employee,
        WorkDate = day,
        InAt = day.ToDateTime(default, DateTimeKind.Utc).AddHours(inHour - 2),
        OutAt = outHour is double hour ? day.ToDateTime(default, DateTimeKind.Utc).AddHours(hour - 2) : null,
        State = outHour is null ? AttendanceRules.Incomplete : AttendanceRules.Completed,
    };

    private static AttendanceDay Result(AttendanceSettings settings, DateOnly day, bool pending = false, params AttendancePeriod[] periods) =>
        AttendanceDiscipline.Evaluate(Employee, "أحمد", null, day, settings, periods, pending, Now, Zone);

    private static readonly AttendanceSettings Full = Settings(
        ("schedule", "08:00-16:00"), ("weekend", "5"), ("late", null), ("lateGrace", "10"), ("earlyLeave", null), ("overtime", null), ("shortage", null), ("absence", null));

    [Theory]
    [InlineData(8.1, 0)]
    [InlineData(8.5, 30)]
    [InlineData(7.5, 0)]
    public void Lateness_within_the_grace_is_ignored_and_beyond_it_counts_from_the_start(double arrival, int late) =>
        Assert.Equal(late, Result(Full, Day, false, Period(Day, arrival, 16)).Late);

    [Fact]
    public void Early_leave_shortage_and_overtime_follow_the_required_hours()
    {
        var early = Result(Full, Day, false, Period(Day, 8, 15));
        Assert.Equal((480, 420, 60, 60, 0), (early.Required, early.Actual, early.Early, early.Shortage, early.Overtime));
        var extra = Result(Full, Day, false, Period(Day, 8, 17.5));
        Assert.Equal((0, 0, 90), (extra.Early, extra.Shortage, extra.Overtime));
        Assert.Equal(0, Result(Settings(("schedule", "08:00-16:00")), Day, false, Period(Day, 9, 15)).Late);
    }

    [Fact]
    public void Someone_not_bound_to_punching_is_never_late_short_or_absent()
    {
        var free = Full.With(new(new Dictionary<string, AttendanceSettingValue> { [AttendanceSettings.MustPunch] = new(false, null) }));
        Assert.False(Result(free, Day).Absent);
        Assert.True(Result(free, Day, false, Period(Day, 10, 13)) is { Late: 0, Early: 0, Shortage: 0, Actual: 180 });
    }

    [Fact]
    public void Nobody_is_absent_on_a_day_off_today_or_with_an_open_question()
    {
        Assert.True(Result(Full, Day).Absent);
        Assert.False(Result(Full, new DateOnly(2026, 12, 18)).Absent);
        Assert.False(Result(Full, new DateOnly(2026, 12, 23)).Absent);
        Assert.False(Result(Full, Day, pending: true).Absent);
        Assert.False(Result(Full.With(Settings(("holidays", "2026-12-22"))), Day).Absent);
        var forgot = Result(Full, Day, false, Period(Day, 8, null));
        Assert.True(forgot is { Absent: false, Open: true, Shortage: 0, Early: 0, Actual: null });
    }

    [Fact]
    public void A_night_shift_ends_the_next_day_and_each_weekday_has_its_own_times()
    {
        var night = Settings(("weekSchedule", "off,20:00-04:00,20:00-04:00,20:00-04:00,20:00-04:00,off,off"), ("late", null), ("earlyLeave", null), ("shortage", null));
        var worked = Result(night, Day, false, Period(Day, 20.25, 27));
        Assert.Equal((480, 405, 15, 60, 75), (worked.Required, worked.Actual, worked.Late, worked.Early, worked.Shortage));
        Assert.True(Result(night, new DateOnly(2026, 12, 20)).Off);
        Assert.Equal(4, night.WorkingWeekdays);
    }

    [Fact]
    public void Break_rounding_and_weekly_hours_change_the_calculation_only()
    {
        var rounded = Result(Settings(("dailyHours", "7.5"), ("breakDeduct", "30"), ("rounding", "15"), ("shortage", null)), Day, false, Period(Day, 8.05, 15.95));
        Assert.Equal((450, 450, 0), (rounded.Required, rounded.Actual, rounded.Shortage));
        Assert.Equal(480, Result(Settings(("weeklyHours", "48"), ("weekend", "5")), Day).Required);
        Assert.False(AttendanceDiscipline.Applies(new()));
    }

    [Fact]
    public void Employee_beats_group_beats_branch_beats_general_and_old_days_keep_their_settings()
    {
        Guid business = Guid.NewGuid(), branch = Guid.NewGuid(), first = Guid.NewGuid(), second = Guid.NewGuid();
        var start = new DateOnly(2026, 12, 1);
        AttendancePolicy.Version Saved(string scope, Guid id, int day, long order, string hours) => new(scope, id, new DateOnly(2026, 12, day), order, Settings(("dailyHours", hours)));
        var policy = new AttendancePolicy(
            [
                Saved(AttendancePolicy.General, business, 1, 1, "8"), Saved(AttendancePolicy.General, business, 20, 2, "9"),
                Saved(AttendancePolicy.Branch, branch, 1, 3, "7"), Saved(AttendancePolicy.Group, first, 5, 4, "6"), Saved(AttendancePolicy.Group, second, 5, 5, "5"),
                Saved(AttendancePolicy.Employee, Employee, 15, 6, "4"),
            ],
            [new(first, Employee, 1, start, new DateOnly(2026, 12, 12)), new(second, Employee, 2, start, null)]);
        int? On(int day, Guid who, Guid? where) => policy.On(new DateOnly(2026, 12, day), who, where).Minutes("dailyHours") / 60;
        var other = Guid.NewGuid();
        Assert.Equal((8, 9), (On(10, other, null), On(21, other, null)));
        Assert.Equal(7, On(21, other, branch));
        // المجموعة الأولى أعلى أولوية، وبعد خروجه منها تحكم الثانية.
        Assert.Equal((7, 6, 5, 4), (On(2, Employee, branch), On(6, Employee, branch), On(12, Employee, branch), On(16, Employee, branch)));
        // إعادة الموظف إلى الموروث.
        Assert.False(new AttendanceSettings().With(Settings(("enabled", null), ("maxOpen", "3"))).On("maxOpen"));
    }

    [Fact]
    public void Settings_values_are_checked_and_a_scoped_override_may_equal_the_default()
    {
        static string? Error(string key, string value) => AttendanceSettings.Clean(new Dictionary<string, AttendanceSettingValue> { [key] = new(true, value) }).Error;
        Assert.Null(Error("schedule", "22:00-06:00"));
        Assert.Null(Error("holidays", "2026-12-25,2027-01-01"));
        Assert.NotNull(Error("schedule", "08:00-08:00"));
        Assert.NotNull(Error("weekend", "7"));
        Assert.NotNull(Error("weekend", "0,1,2,3,4,5,6"));
        Assert.NotNull(Error("weekSchedule", "off,off"));
        Assert.NotNull(Error("dailyHours", "25"));
        var scoped = AttendanceSettings.Clean(new Dictionary<string, AttendanceSettingValue> { ["late"] = new(false, null), ["enabled"] = new(false, null) }, scoped: true).Saved;
        Assert.Contains("late", scoped);
        Assert.DoesNotContain("enabled", scoped);
        Assert.All(AttendanceSettings.Levels, level => Assert.Null(AttendanceSettings.Clean(level.Values).Error));
    }

    [Fact]
    public void An_automatically_closed_period_is_an_estimate_outside_the_total()
    {
        var period = AttendanceRules.Evaluate(Period(Day, 8, 16) with { NeedsReview = true }, Now, new DateOnly(2026, 12, 23), true);
        Assert.Equal(AttendanceRules.Estimated, period.State);
        var summary = AttendanceRules.Summarize(Employee, "أحمد", [period], 0);
        Assert.Equal((0, 1), (summary.CompletedMinutes, summary.Incomplete));
    }
}
