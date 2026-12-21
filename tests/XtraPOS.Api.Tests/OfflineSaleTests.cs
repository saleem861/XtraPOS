using XtraPOS.Api.CentralHost;
using XtraPOS.Api.Sales;
using Xunit;

namespace XtraPOS.Api.Tests;

public sealed class OfflineSaleTests
{
    private static readonly DateTime Now = new(2026, 12, 21, 9, 0, 0, DateTimeKind.Utc);

    [Fact]
    public void KeepsTheRealSaleTime()
    {
        var sold = Now.AddHours(-3);
        Assert.Equal(sold, new OfflineSale(sold, 300000005, null).SoldAt(Now));
    }

    [Fact]
    public void NeverRecordsASaleInTheFuture()
    {
        Assert.Equal(Now, new OfflineSale(Now.AddMinutes(10), null, null).SoldAt(Now));
        Assert.Equal(Now, new OfflineSale(default, null, null).SoldAt(Now));
    }

    [Fact]
    public void KeepsThePriceTheCustomerPaidWhenTheCentralPriceChanged()
    {
        Assert.True(OfflineSale.KeepsSoldPrice("None", 20m, 18m));
        Assert.True(OfflineSale.KeepsSoldPrice(null, 0m, 18m));
        Assert.False(OfflineSale.KeepsSoldPrice("None", 20m, 20m));
        Assert.False(OfflineSale.KeepsSoldPrice("None", null, 18m));
        Assert.False(OfflineSale.KeepsSoldPrice("None", -1m, 18m));
        Assert.False(OfflineSale.KeepsSoldPrice("UnitPrice", 20m, 18m));
    }

    [Fact]
    public void OfflineNumbersStayInsideTheFollowerPointBlock()
    {
        var (first, last) = CentralFollowerRoute.SaleNumberRange(3);
        Assert.Equal(300000001, first);
        Assert.Equal(399999999, last);
    }
}
