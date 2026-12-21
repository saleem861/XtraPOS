using XtraPOS.Api.CentralHost;
using XtraPOS.Api.Devices;
using Xunit;

namespace XtraPOS.Api.Tests;

/// <summary>المالك 21 ديسمبر 2026: رقم الجهاز المحذوف الذي لم يعمل يعود للاستعمال.</summary>
public sealed class PointNumberCleanupTests
{
    [Fact]
    public void ArchivedNumbersNeverPushTheNextNumberUp() =>
        Assert.Equal(5, PosNumberAllocator.SuggestNext([1, 2, 3, 4, 8, PointNumberCleanup.ArchiveBase + 1]));

    [Theory]
    [InlineData("Sales")]
    [InlineData("InventorySessions")]
    [InlineData("CashDrawerCounts")]
    [InlineData("CashTransfers")]
    [InlineData("CashExpenses")]
    [InlineData("CashBudgets")]
    public void DevicesWithMoneyOrStockWorkKeepTheirNumber(string table) =>
        Assert.Contains(PointNumberCleanup.History, item => item.Table == table);

    [Fact]
    public void ArchiveIsOutsideBranchAndFollowerStationNumbers() =>
        Assert.True(PointNumberCleanup.ArchiveBase > CentralFollowerRoute.StationNumber(9999));
}
