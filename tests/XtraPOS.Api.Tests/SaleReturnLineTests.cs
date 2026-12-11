using XtraPOS.Api.Devices;
using XtraPOS.Api.Sales;
using Xunit;

namespace XtraPOS.Api.Tests;

/// <summary>Negative sale quantity returns the item inside the sale (owner decision 2026-12-11).</summary>
public sealed class SaleReturnLineTests
{
    private static readonly SalePaymentService Payments = new(null!);

    [Fact]
    public void A_returned_line_reverses_cost_and_profit()
    {
        var money = SaleLineEconomics.FromOwnerUnit(10m, -2m, -20m, 6m, -2m);
        Assert.Equal(6m, money.UnitCost);
        Assert.Equal(-12m, money.QuantityCost);
        Assert.Equal(4m, money.UnitProfit);
        Assert.Equal(-8m, money.QuantityProfit);
    }

    [Fact]
    public void A_negative_total_is_paid_back_in_one_cash_payment_with_no_change()
    {
        var refund = Payments.NormalizeRefund(new CheckoutPaymentInput { ClientPaymentKey = Guid.NewGuid(), Method = "cash", Amount = -15.5m }, -15.5m);
        Assert.Equal(PaymentMethodCodes.Cash, refund.Method);
        Assert.Equal(-15.5m, refund.Amount);
        Assert.Equal(-15.5m, refund.TenderedAmount);
        Assert.Equal(0m, refund.ChangeAmount);
    }

    [Theory]
    [InlineData("Card", -10)]
    [InlineData("Cash", -9)]
    [InlineData("Cash", 10)]
    public void A_refund_must_be_cash_and_match_the_total(string method, double amount)
    {
        Assert.Throws<SalePaymentException>(() => Payments.NormalizeRefund(
            new CheckoutPaymentInput { ClientPaymentKey = Guid.NewGuid(), Method = method, Amount = (decimal)amount },
            -10m));
    }

    [Fact]
    public void A_positive_payment_is_still_required_to_be_positive()
    {
        Assert.Throws<SalePaymentException>(() => Payments.Normalize(
            new CheckoutPaymentInput { ClientPaymentKey = Guid.NewGuid(), Method = "Cash", Amount = -5m, TenderedAmount = -5m }));
    }

    [Fact]
    public void The_receipt_marks_returned_lines_and_the_cash_paid_back()
    {
        var rows = ReceiptLayout.Build(new ReceiptPrintRequest(
            null, null, "80", "متجر", "فرع", "كاشير", 9, "اليوم", null,
            [new ReceiptPrintLine("خبز", "3", "2", "6"), new ReceiptPrintLine("حليب", "-2", "5", "-10")],
            "0", "-4",
            [new ReceiptPrintPayment("Cash", "-4", "-4", "0")]));
        Assert.Contains(rows, row => row.Right == "حليب (مرتجع)");
        Assert.Contains(rows, row => row.Right == "2 × 5" && row.Left == "‎-10");
        Assert.Contains(rows, row => row.Right == "المجموع" && row.Left == "‎-4 ₪");
        Assert.Contains(rows, row => row.Right == "مُرجع للزبون نقداً" && row.Left == "4");
        Assert.DoesNotContain(rows, row => row.Right == "المستلم");
    }
}
