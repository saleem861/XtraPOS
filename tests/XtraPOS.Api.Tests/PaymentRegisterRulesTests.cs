using XtraPOS.Api.Purchases;
using Xunit;

namespace XtraPOS.Api.Tests;

/// <summary>«الدفعات»: ما يُحسب في الإجمالي وما لا يُحسب، والفلاتر.</summary>
public sealed class PaymentRegisterRulesTests
{
    private static readonly DateOnly Today = new(2026, 12, 26);
    private static readonly PaymentRegisterFilter All = new(Today, Today);

    private static PaymentRegisterItem Row(string kind, decimal amount, string method = "Cash", bool cancelled = false, string party = "مؤسسة الأمل") =>
        new(Guid.NewGuid(), kind, method, Today, DateTime.UtcNow, party, amount, cancelled);

    private static PaymentRegisterItem Cheque(decimal amount, string number, DateOnly due, string method = "Cheque") =>
        Row(PaymentRegisterRules.Supplier, amount, method) with { ChequeNumber = number, DueDate = due, BankName = "بنك فلسطين" };

    [Fact]
    public void Total_IsMoneyThatLeftTheCompany_OncePerPayment()
    {
        var items = new[]
        {
            Row(PaymentRegisterRules.Supplier, 100m),
            Row(PaymentRegisterRules.Supplier, 50m, "Prepaid"),
            Cheque(1000m, "1045", Today.AddDays(30)),
            Cheque(400m, "1044", Today),
            Cheque(300m, "77", Today.AddDays(5), "ExternalCheque"),
            Row(PaymentRegisterRules.Expense, 25m),
            Row(PaymentRegisterRules.Refund, 10m),
            // المال ما زال داخل الشركة: خارج الإجمالي.
            Row(PaymentRegisterRules.Budget, 5000m),
            Row(PaymentRegisterRules.Transfer, 700m),
            // ملغاة: ظاهرة وغير محسوبة.
            Cheque(900m, "1043", Today.AddDays(9)) with { Cancelled = true },
        };

        var summary = PaymentRegisterRules.Summarize(items, Today);

        Assert.Equal(10, summary.Count);
        Assert.Equal(1885m, summary.Total);
        Assert.Equal(185m, summary.Cash);
        Assert.Equal(1400m, summary.Cheques);
        Assert.Equal(300m, summary.ExternalCheques);
        Assert.Equal(summary.Total, summary.Cash + summary.Cheques + summary.ExternalCheques);
        Assert.Equal((2, 1300m), (summary.UpcomingCount, summary.Upcoming));
        Assert.Equal((2, 5700m), (summary.InternalCount, summary.Internal));
        Assert.Equal((1, 900m), (summary.CancelledCount, summary.Cancelled));
    }

    [Fact]
    public void ChequeNumber_MatchesArabicDigitsAndPart_AndHidesCash()
    {
        var cheque = Cheque(10m, "0001045", Today);
        Assert.True(PaymentRegisterRules.Matches(cheque, All with { Cheque = "١٠٤٥" }, Today));
        Assert.True(PaymentRegisterRules.Matches(cheque, All with { Cheque = " 0001045 " }, Today));
        Assert.False(PaymentRegisterRules.Matches(cheque, All with { Cheque = "2045" }, Today));
        Assert.False(PaymentRegisterRules.Matches(Row(PaymentRegisterRules.Supplier, 10m), All with { Cheque = "1" }, Today));
        Assert.True(PaymentRegisterRules.ChequesOnly(All with { Cheque = "1045" }));
        Assert.True(PaymentRegisterRules.ChequesOnly(All with { DateBy = "Due" }));
        Assert.False(PaymentRegisterRules.ChequesOnly(All with { Method = "Cash" }));
    }

    [Theory]
    [InlineData("Cash", 2)]
    [InlineData("Cheque", 1)]
    [InlineData("ExternalCheque", 1)]
    [InlineData("", 4)]
    public void Method_CashIncludesLegacyPrepaid(string method, int expected)
    {
        var items = new[]
        {
            Row(PaymentRegisterRules.Supplier, 1m),
            Row(PaymentRegisterRules.Supplier, 1m, "Prepaid"),
            Cheque(1m, "1", Today),
            Cheque(1m, "2", Today, "ExternalCheque"),
        };
        Assert.Equal(expected, items.Count(item => PaymentRegisterRules.Matches(item, All with { Method = method }, Today)));
    }

    [Fact]
    public void KindDueStatusAmountAndNames()
    {
        var soon = Cheque(500m, "9", Today.AddDays(1)) with { BranchName = "الخليل", UserName = "طارق", ReceiverName = "أحمد", Invoices = [new(7, 500m)] };
        bool Hit(PaymentRegisterFilter filter) => PaymentRegisterRules.Matches(soon, filter, Today);
        Assert.True(Hit(All with { Kind = "External" }));
        Assert.False(Hit(All with { Kind = "Internal" }));
        Assert.True(Hit(All with { Due = "Upcoming" }));
        Assert.False(Hit(All with { Due = "Passed" }));
        Assert.True(PaymentRegisterRules.Matches(soon with { DueDate = Today }, All with { Due = "Passed" }, Today));
        Assert.False(Hit(All with { Status = "Cancelled" }));
        Assert.True(Hit(All with { Min = 500m, Max = 500m }));
        Assert.False(Hit(All with { Min = 500.01m }));
        Assert.False(Hit(All with { Max = 499m }));
        Assert.True(Hit(All with { Branch = "الخليل", User = "طارق", Bank = "بنك فلسطين" }));
        Assert.False(Hit(All with { Branch = "دورا" }));
        Assert.True(Hit(All with { Search = "الامل" }));
        Assert.True(Hit(All with { Search = "احمد" }));
        Assert.True(Hit(All with { Search = "7" }));
        Assert.False(Hit(All with { Search = "النور" }));
    }

    [Fact]
    public void StatusTexts()
    {
        Assert.Equal("لم يستحق بعد", PaymentRegisterRules.StatusText(Cheque(1m, "1", Today.AddDays(1)), Today));
        Assert.Equal("مستحق", PaymentRegisterRules.StatusText(Cheque(1m, "1", Today), Today));
        Assert.Equal("مدفوعة", PaymentRegisterRules.StatusText(Row(PaymentRegisterRules.Expense, 1m), Today));
        Assert.Equal("ملغاة", PaymentRegisterRules.StatusText(Row(PaymentRegisterRules.Expense, 1m, cancelled: true), Today));
    }
}
