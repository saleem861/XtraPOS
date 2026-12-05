using XtraPOS.Api.Purchases;
using Xunit;

namespace XtraPOS.Api.Tests;

public sealed class PurchaseRulesTests
{
    private static readonly Guid Piece = Guid.NewGuid();
    private static readonly Guid Other = Guid.NewGuid();

    [Fact]
    public void Company_cost_blends_all_branches_with_the_invoice()
    {
        // 90 قطعة في كل الفروع بتكلفة 10، والفاتورة 10 قطع بتكلفة 20 → (900 + 200) ÷ 100 = 11.
        Assert.Equal(11m, PurchaseRules.CompanyCost(90m, 10m, 10m, 20m));
    }

    [Fact]
    public void Company_cost_takes_the_invoice_cost_without_quantity_or_cost()
    {
        Assert.Equal(20m, PurchaseRules.CompanyCost(0m, 10m, 5m, 20m));
        Assert.Equal(20m, PurchaseRules.CompanyCost(-3m, 10m, 5m, 20m));
        Assert.Equal(20m, PurchaseRules.CompanyCost(40m, null, 5m, 20m));
        Assert.Equal(20m, PurchaseRules.CompanyCost(40m, 0m, 5m, 20m));
    }

    [Fact]
    public void Piece_and_carton_of_one_owner_are_one_total()
    {
        // 2 كرتونة × 12 بـ 120 = 240، و6 قطع بـ 9 = 54 → S = 30، A = 294 ÷ 30 = 9.8.
        var totals = PurchaseRules.OwnerTotals([new(Piece, 24m, 240m), new(Piece, 6m, 54m), new(Other, 1m, 5m)]);
        var piece = Assert.Single(totals, total => total.OwnerItemId == Piece);
        Assert.Equal(30m, piece.Quantity);
        Assert.Equal(9.8m, piece.AverageCost);
        Assert.Equal(2, totals.Count);
    }

    [Fact]
    public void Unapproval_restores_the_exact_cost_when_nothing_changed_since()
    {
        Assert.Equal(10m, PurchaseRules.CostAfterUnapproval(11m, 10m, 11m, laterApproval: false, 100m, 10m, 20m));
    }

    [Fact]
    public void Unapproval_reverses_the_average_after_a_later_change()
    {
        // التكلفة الحالية 12 على 100 قطعة، والفاتورة 10 بـ 30 → (1200 − 300) ÷ 90 = 10.
        Assert.Equal(10m, PurchaseRules.CostAfterUnapproval(12m, 10m, 11m, laterApproval: false, 100m, 10m, 30m));
        Assert.Equal(10m, PurchaseRules.CostAfterUnapproval(11m, 9m, 11m, laterApproval: true, 100m, 10m, 20m));
    }

    [Fact]
    public void Unapproval_keeps_the_cost_when_reversal_would_distort_it()
    {
        // بعد بيع معظم الكمية: المقام سالب أو الناتج سالب → تبقى التكلفة الحالية (ثغرة القديم).
        Assert.Equal(12m, PurchaseRules.CostAfterUnapproval(12m, 10m, 11m, laterApproval: false, 5m, 10m, 30m));
        Assert.Equal(12m, PurchaseRules.CostAfterUnapproval(12m, 10m, 11m, laterApproval: false, 20m, 10m, 30m));
    }

    [Fact]
    public void Unapproval_without_a_previous_cost_keeps_the_current_one()
    {
        Assert.Equal(20m, PurchaseRules.CostAfterUnapproval(20m, null, 20m, laterApproval: false, 10m, 10m, 20m));
    }

    [Fact]
    public void Supplier_key_merges_spelling_variants()
    {
        Assert.Equal(PurchaseRules.SupplierKey("مؤسسة  الأمل"), PurchaseRules.SupplierKey(" مؤسسه الامل "));
        Assert.Equal(PurchaseRules.SupplierKey("Al Amal Co"), PurchaseRules.SupplierKey("al amal co"));
        Assert.NotEqual(PurchaseRules.SupplierKey("الأمل"), PurchaseRules.SupplierKey("الأمل 2"));
        Assert.Equal("مؤسسة الأمل", PurchaseRules.CleanName("  مؤسسة   الأمل "));
    }

    [Fact]
    public void Lines_need_positive_quantity_and_approval_needs_a_cost()
    {
        Assert.Throws<PurchaseException>(() => PurchaseRules.ValidateLine(0m, 5m, "1"));
        Assert.Throws<PurchaseException>(() => PurchaseRules.ValidateLine(2m, -1m, "1"));
        PurchaseRules.ValidateLine(2m, 0m, "1");
        Assert.Throws<PurchaseException>(() => PurchaseRules.RequireApprovable([("1", 2m, 0m)]));
        Assert.Throws<PurchaseException>(() => PurchaseRules.RequireApprovable([]));
        PurchaseRules.RequireApprovable([("1", 2m, 3m)]);
    }

    [Fact]
    public void Payment_method_defaults_to_credit()
    {
        Assert.Equal("Credit", PurchasePaymentMethods.Normalize(null));
        Assert.Equal("Cash", PurchasePaymentMethods.Normalize("cash"));
        Assert.Throws<PurchaseException>(() => PurchasePaymentMethods.Normalize("card"));
    }
}
