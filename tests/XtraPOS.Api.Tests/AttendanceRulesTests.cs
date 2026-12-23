using XtraPOS.Api.Attendance;
using XtraPOS.Api.CentralHost;
using XtraPOS.Api.Data.Central;
using Xunit;

namespace XtraPOS.Api.Tests;

public sealed class AttendanceRulesTests
{
    private static readonly DateTime Now = new(2026, 12, 23, 12, 0, 0, DateTimeKind.Utc);
    private static readonly DateOnly Today = new(2026, 12, 23);
    private static readonly TimeZoneInfo Zone = TimeZoneInfo.CreateCustomTimeZone("test", TimeSpan.FromHours(2), "test", "test");

    private static AttendancePeriod Period(int day, double inHour, double? outHour, bool review = false, string source = "Punch") => AttendanceRules.Evaluate(new AttendancePeriod
    {
        Id = Guid.NewGuid(),
        WorkDate = new DateOnly(2026, 12, day),
        InAt = new DateTime(2026, 12, day, 0, 0, 0, DateTimeKind.Utc).AddHours(inHour),
        OutAt = outHour is double hour ? new DateTime(2026, 12, day, 0, 0, 0, DateTimeKind.Utc).AddHours(hour) : null,
        InSource = source,
        OutSource = outHour is null ? null : source,
        NeedsReview = review,
    }, Now, Today, true);

    [Fact]
    public void Completed_running_and_incomplete_time_stay_separate()
    {
        var periods = new[] { Period(20, 6, 14), Period(21, 6, 13.5, source: "Correction"), Period(22, 6, null), Period(23, 8, null) };
        var summary = AttendanceRules.Summarize(Guid.Empty, "أحمد", periods, 2);
        Assert.Equal(4, summary.WorkDays);
        Assert.Equal(15 * 60 + 30, summary.CompletedMinutes);
        Assert.Equal(465, summary.AverageMinutes);
        Assert.Equal(240, summary.RunningMinutes);
        Assert.Equal((1, 2, 1), (summary.Incomplete, summary.Forgotten, summary.Corrected));
        Assert.Null(periods[2].Minutes);
    }

    [Fact]
    public void A_month_of_only_incomplete_records_has_no_average()
    {
        Assert.Null(AttendanceRules.Summarize(Guid.Empty, "أحمد", [Period(20, 6, null)], 0).AverageMinutes);
    }

    [Fact]
    public void An_overnight_shift_stays_open_only_while_allowed_or_confirmed()
    {
        var night = new AttendancePeriod { WorkDate = Today.AddDays(-1), InAt = Now.AddHours(-14) };
        Assert.Equal(AttendanceRules.Working, AttendanceRules.StateOf(night, Now, Today, true));
        Assert.Equal(AttendanceRules.Incomplete, AttendanceRules.StateOf(night, Now, Today, false));
        var old = night with { InAt = Now.AddHours(-20) };
        Assert.Equal(AttendanceRules.Incomplete, AttendanceRules.StateOf(old, Now, Today, true));
        Assert.Equal(AttendanceRules.Working, AttendanceRules.StateOf(old with { ConfirmedOpenAt = Now.AddHours(-1) }, Now, Today, true));
        Assert.Equal(AttendanceRules.Incomplete, AttendanceRules.StateOf(night with { NeedsReview = true }, Now, Today, true));
    }

    [Fact]
    public void A_shift_stays_open_past_midnight_until_the_new_day_begins()
    {
        var zone = TimeZoneInfo.FindSystemTimeZoneById("Asia/Hebron");
        var date = new DateOnly(2026, 12, 20);
        DateTime At(int day, string time) => AttendanceRules.ToUtc(date.AddDays(day), time, zone)!.Value;
        var shifts = new AttendanceSettings().Shifts;
        AttendancePeriod From(string time) => new() { WorkDate = date, InAt = At(0, time) };
        string State(string start, string time, ShiftRules rules) => AttendanceRules.StateOf(From(start), At(1, time), date.AddDays(1), rules);
        Assert.Equal(AttendanceRules.Working, State("08:00", "04:00", shifts));
        Assert.Equal(20 * 60, AttendanceRules.Evaluate(From("08:00"), At(1, "04:00"), date.AddDays(1), shifts).Minutes);
        // نسي الانصراف: يُسأل عند حضوره في صباح اليوم التالي.
        foreach (var start in new[] { "08:00", "15:00", "18:00" }) Assert.Equal(AttendanceRules.Incomplete, State(start, "09:00", shifts));
        // مناوبة ليلية.
        Assert.Equal(AttendanceRules.Working, State("22:00", "07:30", shifts));
        // الساعة قابلة للتغيير.
        var five = new AttendanceSettings(new Dictionary<string, AttendanceSettingValue> { ["newDay"] = new(true, "5") }).Shifts;
        Assert.Equal(AttendanceRules.Working, State("08:00", "05:30", shifts));
        Assert.Equal(AttendanceRules.Incomplete, State("08:00", "05:30", five));
        // حد وضعه المدير يُحترم كما هو.
        Assert.Equal(AttendanceRules.Incomplete, State("08:00", "04:00", new ShiftRules(true, 14)));
    }

    [Theory]
    [InlineData(6, 14, true)]
    [InlineData(4, 7, true)]
    [InlineData(13, 15, true)]
    [InlineData(14, 16, false)]
    [InlineData(3, 6, false)]
    public void Overlapping_periods_are_found(double from, double to, bool overlaps)
    {
        var day = new DateTime(2026, 12, 20, 0, 0, 0, DateTimeKind.Utc);
        var existing = Period(20, 6, 14);
        Assert.Equal(overlaps, AttendanceRules.Overlap(day.AddHours(from), day.AddHours(to), null, [existing], Now) is not null);
        Assert.Null(AttendanceRules.Overlap(day.AddHours(from), day.AddHours(to), existing.Id, [existing], Now));
    }

    [Fact]
    public void A_lone_entry_inside_another_period_overlaps()
    {
        var day = new DateTime(2026, 12, 20, 0, 0, 0, DateTimeKind.Utc);
        Assert.NotNull(AttendanceRules.Overlap(day.AddHours(8), null, null, [Period(20, 6, 14)], Now));
        Assert.Null(AttendanceRules.Overlap(day.AddHours(14), null, null, [Period(20, 6, 14)], Now));
    }

    [Fact]
    public void Requested_times_are_shop_time_and_may_cross_midnight()
    {
        var day = new DateOnly(2026, 12, 20);
        var (inAt, outAt, error) = AttendanceRules.Times(day, "20:00", "02:30", null, true, Now, Zone);
        Assert.Null(error);
        Assert.Equal(new DateTime(2026, 12, 20, 18, 0, 0), inAt);
        Assert.Equal(new DateTime(2026, 12, 21, 0, 30, 0), outAt);
        Assert.NotNull(AttendanceRules.Times(day, "20:00", "02:30", null, false, Now, Zone).Error);
        Assert.NotNull(AttendanceRules.Times(Today, "15:00", null, null, true, Now, Zone).Error);
        Assert.NotNull(AttendanceRules.Times(day, "25:00", null, null, true, Now, Zone).Error);
    }

    [Fact]
    public void Defaults_are_the_simple_level_and_only_differences_are_saved()
    {
        var defaults = new AttendanceSettings();
        Assert.True(defaults.On("enabled") && defaults.On("overnight") && defaults.On("requireApproval"));
        Assert.False(defaults.On("confirmPunch") || defaults.On("multiplePeriods") || defaults.On("requireReason") || defaults.On("supervisorManual"));
        Assert.Null(defaults.Number("monthlyLimit"));
        Assert.Null(defaults.Date("lockPeriods"));

        Assert.Equal("{}", AttendanceSettings.Clean(defaults.Effective()).Saved);
        var (saved, error) = AttendanceSettings.Clean(new Dictionary<string, AttendanceSettingValue> { ["monthlyLimit"] = new(true, "3"), ["lockPeriods"] = new(true, "2026-11-30"), ["unknown"] = new(true, null) });
        Assert.Null(error);
        Assert.DoesNotContain("unknown", saved);
        Assert.Equal(3, AttendanceSettings.Parse(saved).Number("monthlyLimit"));
        Assert.Equal(new DateOnly(2026, 11, 30), AttendanceSettings.Parse(saved).Date("lockPeriods"));
        Assert.NotNull(AttendanceSettings.Clean(new Dictionary<string, AttendanceSettingValue> { ["monthlyLimit"] = new(true, "0") }).Error);
    }

    [Fact]
    public void Phones_reach_central_and_the_migration_is_embedded()
    {
        Assert.True(CentralFollowerRoute.IsSalePath("/api/attendance/punch"));
        Assert.Equal("092_CentralAttendance", CentralMigrationRunner.AttendanceMigrationId);
        using var stream = typeof(AttendanceRules).Assembly.GetManifestResourceStream("XtraPOS.Api.Data.Shared.StaffAttendance.sql");
        Assert.NotNull(stream);
    }
}
