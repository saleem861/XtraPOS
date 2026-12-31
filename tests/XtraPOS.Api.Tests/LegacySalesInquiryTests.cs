using XtraPOS.Api.Sales;
using Xunit;

namespace XtraPOS.Api.Tests;

public class LegacySalesInquiryTests
{
    private static LegacySalesInquiry.Criteria Criteria(string? code = "03", string? item = null, bool match = false, DateOnly? day = null, bool modified = false, string[]? classes = null) =>
        new(Guid.NewGuid(), "الفرع الاول", code, day, day, null, null, null, item, match, null, null, null, null, null, classes ?? [], modified);

    [Fact]
    public void Build_FiltersBranchByCodeOtherwiseByName()
    {
        var byCode = LegacySalesInquiry.Build(Criteria());
        Assert.Contains("branch.BranchCode = @lgBranchCode", byCode.Where);
        Assert.DoesNotContain("BranchName", byCode.Where);

        var byName = LegacySalesInquiry.Build(Criteria(code: ""));
        Assert.Contains("branch.BranchName = @lgBranchName", byName.Where);
    }

    [Fact]
    public void Build_WithoutASelectedBranchUsesTheDeviceBranch()
    {
        var device = LegacySalesInquiry.Build(Criteria() with { BranchId = Guid.NewGuid() });
        Assert.Contains("legacy.BranchID = @lgBranch", device.Where);
        Assert.DoesNotContain("BranchCode", device.Where);
    }

    [Fact]
    public void SaleId_RoundTripsAndNeverMatchesARealSale()
    {
        Assert.Equal(46889, LegacySalesInquiry.LegacyInvoiceId(LegacySalesInquiry.SaleId(46889)));
        Assert.Null(LegacySalesInquiry.LegacyInvoiceId(Guid.Empty));
        Assert.Null(LegacySalesInquiry.LegacyInvoiceId(Guid.NewGuid()));
    }

    [Fact]
    public void Overlaps_OnlyWhenOldSalesReachTheFirstNewDay()
    {
        var day = new DateOnly(2026, 12, 30);
        Assert.True(LegacySalesInquiry.Overlaps(day, day.AddDays(1)));
        Assert.True(LegacySalesInquiry.Overlaps(day, day));
        Assert.False(LegacySalesInquiry.Overlaps(day, day.AddDays(-1)));
        Assert.False(LegacySalesInquiry.Overlaps(null, day));
        Assert.False(LegacySalesInquiry.Overlaps(day, null));
    }

    [Fact]
    public void Build_UsesLocalSaleDatesAndOptionalFilters()
    {
        var filter = LegacySalesInquiry.Build(Criteria(item: "36510", day: new DateOnly(2026, 12, 1), modified: true, classes: ["ألبان"]));
        Assert.Contains("legacyLine.SaleDate >= @lgDateFrom AND legacyLine.SaleDate <= @lgDateTo", filter.Where);
        Assert.Contains("legacyLine.ParentItemNumber = @lgItem", filter.Where);
        Assert.Contains("legacyLine.IsModified = 1", filter.Where);
        Assert.Contains("@lgClass0", filter.Where);
        Assert.All(filter.Parameters, parameter => Assert.StartsWith("@lg", parameter.ParameterName));

        var exact = LegacySalesInquiry.Build(Criteria(item: "36510", match: true));
        Assert.Contains("legacyLine.ItemNumber = @lgItem", exact.Where);
        Assert.DoesNotContain("ParentItemNumber", exact.Where);
    }

    [Theory]
    [InlineData(30, 0, 50, 0, 30, 0, 20)]
    [InlineData(30, 50, 50, 30, 0, 20, 50)]
    [InlineData(0, 100, 50, 0, 0, 100, 50)]
    [InlineData(120, 50, 50, 50, 50, 0, 0)]
    public void SplitPage_PutsVellPosSalesFirstThenArchive(int newTotal, int skip, int take, int newSkip, int newTake, int legacySkip, int legacyTake) =>
        Assert.Equal((newSkip, newTake, legacySkip, legacyTake), LegacySalesInquiry.SplitPage(newTotal, skip, take));

    [Fact]
    public void LocalToUtc_ConvertsPalestineLocalTime()
    {
        var zone = TimeZoneInfo.CreateCustomTimeZone("Test-Plus-Two", TimeSpan.FromHours(2), "Test-Plus-Two", "Test-Plus-Two");
        var utc = LegacySalesInquiry.LocalToUtc(new DateTime(2026, 12, 1, 18, 0, 0), zone);
        Assert.Equal(new DateTime(2026, 12, 1, 16, 0, 0, DateTimeKind.Utc), utc);
        Assert.Equal(DateTimeKind.Utc, utc!.Value.Kind);
        Assert.Null(LegacySalesInquiry.LocalToUtc(null, zone));
    }

    [Fact]
    public void AddTotals_AddsArchiveToVellPosBranchTotals() =>
        Assert.Equal((12, 150m, 140m, 30m), LegacySalesInquiry.AddTotals((2, 50m, 40m, 10m), (10, 100m, 100m, 20m)));

    [Fact]
    public void BranchTotalsSql_GroupsInvoicesByBranchAndLocalDate()
    {
        Assert.Contains("GROUP BY legacy.BranchID", LegacySalesInquiry.BranchTotalsSql);
        Assert.Contains("legacy.SaleDate >= @from AND legacy.SaleDate <= @to", LegacySalesInquiry.BranchTotalsSql);
    }
}
