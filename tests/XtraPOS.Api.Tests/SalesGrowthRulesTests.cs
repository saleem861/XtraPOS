using XtraPOS.Api.Devices;
using XtraPOS.Api.Sales;
using Xunit;

namespace XtraPOS.Api.Tests;

public sealed class SalesGrowthRulesTests
{
    [Fact]
    public void Defaults_AreLegacyFormula_GregorianMonth_Evening16()
    {
        Assert.Equal("legacy", SalesGrowthRules.NormalizeFormula(null));
        Assert.Equal("legacy", SalesGrowthRules.NormalizeFormula("unknown"));
        Assert.Equal("gregorian", SalesGrowthRules.NormalizeCalendar(null));
        Assert.Equal("hijri", SalesGrowthRules.NormalizeCalendar("hijri"));
        Assert.Equal(new TimeSpan(16, 0, 0), SalesGrowthRules.NormalizeShiftStart(null));
        Assert.Equal(new TimeSpan(17, 0, 0), SalesGrowthRules.NormalizeShiftStart("17:00"));
        Assert.Equal(new TimeSpan(16, 0, 0), SalesGrowthRules.NormalizeShiftStart("03:00"));
        Assert.Equal("legacy", PosDeviceSettingsCatalog.Find(PosDeviceSettingsCatalog.GrowthFormula)!.DefaultValue.ToString());
        Assert.Equal("gregorian", PosDeviceSettingsCatalog.Find(PosDeviceSettingsCatalog.GrowthCalendar)!.DefaultValue.ToString());
    }

    [Theory]
    [InlineData(1, 1)]
    [InlineData(7, 1)]
    [InlineData(8, 2)]
    [InlineData(21, 3)]
    [InlineData(22, 4)]
    [InlineData(31, 4)]
    public void WeekOfMonth_MatchesLegacyBuckets(int day, int week) => Assert.Equal(week, SalesGrowthRules.WeekOfMonth(day));

    [Fact]
    public void LegacyGregorian_SameWeekdaySameWeekSameMonth_PreviousFiveYears()
    {
        var today = new DateOnly(2026, 12, 14); // Monday, week 2 (8-14)
        var dates = SalesGrowthRules.BaselineDates(today, "legacy", "gregorian");
        Assert.Equal(5, dates.Count);
        Assert.All(dates, date =>
        {
            Assert.Equal(DayOfWeek.Monday, date.DayOfWeek);
            Assert.Equal(12, date.Month);
            Assert.InRange(date.Day, 8, 14);
            Assert.InRange(date.Year, 2021, 2025);
        });
        Assert.Contains(new DateOnly(2025, 12, 8), dates);
    }

    [Fact]
    public void LegacyGregorian_Day30UsesWeek22To28()
    {
        var dates = SalesGrowthRules.BaselineDates(new DateOnly(2026, 12, 30), "legacy", null);
        Assert.All(dates, date => Assert.InRange(date.Day, 22, 28));
    }

    [Fact]
    public void LegacyHijri_UsesSameHijriMonth()
    {
        var calendar = new System.Globalization.HijriCalendar();
        var today = new DateOnly(2026, 2, 25); // around Ramadan 1447
        var month = calendar.GetMonth(today.ToDateTime(TimeOnly.MinValue));
        var dates = SalesGrowthRules.BaselineDates(today, "legacy", "hijri");
        Assert.NotEmpty(dates);
        Assert.All(dates, date =>
        {
            Assert.Equal(today.DayOfWeek, date.DayOfWeek);
            Assert.Equal(month, calendar.GetMonth(date.ToDateTime(TimeOnly.MinValue)));
        });
    }

    [Fact]
    public void SimpleFormulas()
    {
        var today = new DateOnly(2026, 12, 14);
        Assert.Equal([new DateOnly(2026, 12, 7)], SalesGrowthRules.BaselineDates(today, "lastWeek", null));
        Assert.Equal(4, SalesGrowthRules.BaselineDates(today, "fourWeeks", null).Count);
        Assert.Equal([new DateOnly(2025, 12, 15)], SalesGrowthRules.BaselineDates(today, "lastYear", "gregorian"));
        var hijri = SalesGrowthRules.BaselineDates(today, "lastYear", "hijri").Single();
        Assert.Equal(today.DayOfWeek, hijri.DayOfWeek);
        Assert.InRange(today.DayNumber - hijri.DayNumber, 350, 358);
    }

    [Fact]
    public void Shift_SplitsMorningAndEvening()
    {
        var start = new TimeSpan(16, 0, 0);
        Assert.Equal("الوردية الصباحية", SalesGrowthRules.ShiftAt(new TimeSpan(10, 0, 0), start).Label);
        var evening = SalesGrowthRules.ShiftAt(new TimeSpan(18, 0, 0), start);
        Assert.Equal("الوردية المسائية", evening.Label);
        Assert.Equal(TimeSpan.FromHours(24), evening.To);
    }

    [Fact]
    public void Gauge_ComparesSoFar_AndIgnoresDaysWithoutSales()
    {
        var gauge = SalesGrowthRules.Gauge("اليوم", 1200m, [(1000m, 3000m), (1000m, 3000m), (0m, 0m)]);
        Assert.Equal(2, gauge.Samples);
        Assert.Equal(20, gauge.GrowthPercent);
        Assert.Equal(40, gauge.ProgressPercent);
        var down = SalesGrowthRules.Gauge("اليوم", 750m, [(1000m, 2000m)]);
        Assert.Equal(-25, down.GrowthPercent);
        var none = SalesGrowthRules.Gauge("اليوم", 500m, []);
        Assert.Null(none.GrowthPercent);
        Assert.Equal(0, none.Samples);
    }
}
