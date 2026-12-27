using XtraPOS.Api.Purchases;
using Xunit;

namespace XtraPOS.Api.Tests;

public sealed class PurchaseRulesTests
{
    private static readonly Guid Piece = Guid.NewGuid();
    private static readonly Guid Other = Guid.NewGuid();

    [Theory]
    [InlineData(7, 21.4286, 150, 150)]      // 7 × 21.4286 = 150.0002، والمستخدم كتب 150
    [InlineData(-7, 21.4286, -150, -150)]
    [InlineData(1200, 0.0833, 100, 100)]
    [InlineData(10, 11, 999, 110)]          // لا يطابق الكمية × التكلفة: يُحسب منهما
    [InlineData(7, 21.4286, -150, 150.0002)]
    public void Typed_line_total_is_kept_when_it_only_differs_by_cost_rounding(double quantity, double cost, double typed, double expected)
    {
        Assert.Equal((decimal)expected, PurchaseRules.LineTotal((decimal)quantity, (decimal)cost, (decimal)typed));
        Assert.Equal(PurchaseRules.LineTotal((decimal)quantity, (decimal)cost), PurchaseRules.LineTotal((decimal)quantity, (decimal)cost, null));
    }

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
        // الكمية السالبة = مرتجع للتاجر.
        PurchaseRules.ValidateLine(-3m, 5m, "1");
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

    // ------------------------------------------------------------------
    // مرتجع للتاجر (19 ديسمبر 2026)
    // ------------------------------------------------------------------

    [Fact]
    public void Return_takes_the_returned_value_out_of_the_moving_average()
    {
        // 15 قطعة بتكلفة 2.6667، أُرجعت 6 بسعر 3 → (40.0005 − 18) ÷ 9 = 2.4445.
        Assert.Equal(2.4445m, PurchaseRules.CompanyCost(15m, 2.6667m, -6m, 3m));
        // الإرجاع بالتكلفة الحالية نفسها لا يغيّرها.
        Assert.Equal(5m, PurchaseRules.CompanyCost(100m, 5m, -40m, 5m));
    }

    [Fact]
    public void Return_keeps_the_cost_when_nothing_is_left_or_the_result_is_not_positive()
    {
        Assert.Equal(4m, PurchaseRules.CompanyCost(6m, 4m, -6m, 10m));
        Assert.Equal(4m, PurchaseRules.CompanyCost(0m, 4m, -2m, 10m));
        // سعر إرجاع أعلى بكثير يجعل الناتج سالباً → تبقى التكلفة.
        Assert.Equal(4m, PurchaseRules.CompanyCost(10m, 4m, -5m, 20m));
        // بلا تكلفة معروفة: سعر الإرجاع.
        Assert.Equal(3m, PurchaseRules.CompanyCost(10m, null, -5m, 3m));
        Assert.Throws<PurchaseException>(() => PurchaseRules.CompanyCost(10m, 4m, 0m, 3m));
    }

    [Fact]
    public void Unapproving_a_return_puts_the_value_back_into_the_average()
    {
        // بعد المرتجع: 9 قطع بـ 2.4445. عكسه (6 بسعر 3) → (22.0005 + 18) ÷ 15 = 2.6667.
        Assert.Equal(2.6667m, PurchaseRules.CostAfterUnapproval(2.4445m, 2.6667m, 2.5m, true, 9m, -6m, 3m));
        // لم تتغير التكلفة بعده: تعود كما كانت.
        Assert.Equal(2.6667m, PurchaseRules.CostAfterUnapproval(2.4445m, 2.6667m, 2.4445m, false, 9m, -6m, 3m));
    }

    [Fact]
    public void Return_totals_are_negative_with_a_positive_average()
    {
        var totals = PurchaseRules.OwnerTotals([new(Piece, -24m, -48m), new(Piece, -6m, -15m)]);
        var total = Assert.Single(totals);
        Assert.Equal(-30m, total.Quantity);
        Assert.Equal(2.1m, total.AverageCost);
    }

    [Fact]
    public void Return_value_is_split_over_the_invoices_without_losing_a_fils()
    {
        Assert.Equal([15m, 3m], PurchaseReturnRules.SplitAmount(18m, [5m, 1m]));
        var thirds = PurchaseReturnRules.SplitAmount(10m, [1m, 1m, 1m]);
        Assert.Equal(10m, thirds.Sum());
        Assert.Equal(3.3333m, thirds[0]);
        Assert.Equal(3.3334m, thirds[2]);
    }

    [Fact]
    public void Return_links_are_merged_and_must_cover_the_whole_quantity_on_approval()
    {
        var a = Guid.NewGuid();
        var b = Guid.NewGuid();
        var links = PurchaseReturnRules.Clean([new(a, 2m), new(b, 1m), new(a, 1m)], "1");
        Assert.Equal(2, links.Count);
        Assert.Equal(3m, links[0].Quantity);
        PurchaseReturnRules.RequireNotOver(-5m, links, "1");
        Assert.Throws<PurchaseException>(() => PurchaseReturnRules.RequireNotOver(-3m, links, "1"));
        Assert.Throws<PurchaseException>(() => PurchaseReturnRules.RequireFullyLinked(-5m, links, "1"));
        Assert.Throws<PurchaseException>(() => PurchaseReturnRules.RequireFullyLinked(-1m, [], "1"));
        PurchaseReturnRules.RequireFullyLinked(-4m, links, "1");
        Assert.Throws<PurchaseException>(() => PurchaseReturnRules.Clean([new(a, 0m)], "1"));
        Assert.Throws<PurchaseException>(() => PurchaseReturnRules.Clean([new(Guid.Empty, 1m)], "1"));
    }

    [Fact]
    public void One_owner_is_bought_or_returned_in_an_invoice_not_both()
    {
        PurchaseReturnRules.RequireOneDirectionPerOwner([(Piece, 2m, "1"), (Other, -1m, "2")]);
        Assert.Throws<PurchaseException>(() => PurchaseReturnRules.RequireOneDirectionPerOwner([(Piece, 12m, "1"), (Piece, -1m, "1-C")]));
        Assert.Equal(0m, PurchaseReturnRules.Available(5m, 7m));
    }

    [Fact]
    public void Ledger_rows_put_each_return_on_its_source_invoice()
    {
        var entry = Guid.NewGuid();
        var a = Guid.NewGuid();
        var b = Guid.NewGuid();
        List<PurchaseReturnCredit> credits = [new(a, 7, "T-7", 3m), new(b, 8, null, 15m)];

        // فاتورة مرتجع كاملة: الإجمالي −18، لا قيد لها، والقيد الأول يأخذ معرّف الرسالة.
        var pure = PurchaseReturnLedger.Rows(entry, approve: true, -18m, credits);
        Assert.False(pure.HasOwnRow);
        Assert.Equal(entry, pure.AnchorId);
        Assert.Equal(entry, pure.Returns[0].EntryId);
        Assert.Equal([-3m, -15m], pure.Returns.Select(row => row.Amount));
        Assert.Equal(-18m, pure.Returns.Sum(row => row.Amount));
        Assert.Equal(PurchaseReturnLedger.Derive(entry, b), pure.Returns[1].EntryId);

        // فاتورة فيها شراء 100 ومرتجع 18: الإجمالي 82 → قيد الفاتورة 100 وقيدا مرتجع.
        var mixed = PurchaseReturnLedger.Rows(entry, approve: true, 82m, credits);
        Assert.True(mixed.HasOwnRow);
        Assert.Equal(100m, mixed.OwnAmount);
        Assert.Equal(82m, mixed.OwnAmount + mixed.Returns.Sum(row => row.Amount));
        Assert.NotEqual(entry, mixed.Returns[0].EntryId);

        // إلغاء التثبيت يعكس كل قيد.
        var undo = PurchaseReturnLedger.Rows(entry, approve: false, -82m, credits);
        Assert.Equal(-100m, undo.OwnAmount);
        Assert.Equal([3m, 15m], undo.Returns.Select(row => row.Amount));

        // بلا مرتجع: كما كان دائماً.
        var plain = PurchaseReturnLedger.Rows(entry, approve: true, 50m, null);
        Assert.True(plain.HasOwnRow);
        Assert.Equal(50m, plain.OwnAmount);
        Assert.Empty(plain.Returns);
    }

    [Fact]
    public void Purchase_return_migrations_have_their_numbers()
    {
        Assert.Equal("085_PurchaseReturns", XtraPOS.Api.Data.Migrations.MigrationRunner.PurchaseReturnsMigrationId);
        Assert.Equal("086_CentralPurchaseReturns", XtraPOS.Api.Data.Central.CentralMigrationRunner.PurchaseReturnsMigrationId);
    }

    [Fact]
    public void Previous_cost_family_takes_the_piece_and_every_pack_of_it()
    {
        // حبة ← علبة 10 حبات ← كرتونة 5 علب. صنف آخر لا علاقة له لا يدخل.
        var piece = Guid.NewGuid();
        var box = Guid.NewGuid();
        var carton = Guid.NewGuid();
        var stranger = Guid.NewGuid();
        var strangerBox = Guid.NewGuid();
        var links = new List<XtraPOS.Api.Catalog.StockUnitLink>
        {
            new(box, piece, 10m),
            new(carton, box, 5m),
            new(strangerBox, stranger, 20m),
        };

        var family = PurchasePreviousCost.Family([box], links).ToDictionary(member => member.Item);

        Assert.Equal(3, family.Count);
        Assert.All(family.Values, member => Assert.Equal(piece, member.Owner));
        Assert.Equal(1m, family[piece].Factor);
        Assert.Equal(10m, family[box].Factor);
        Assert.Equal(50m, family[carton].Factor);
    }

    [Fact]
    public void Previous_cost_converts_the_piece_cost_to_the_line_unit()
    {
        // آخر شراء كان كرتونة (50 حبة) بـ 100 → الحبة 2 → العلبة (10 حبات) 20.
        Assert.Equal(20m, PurchasePreviousCost.InLineUnit(100m / 50m, 10m));
        Assert.Equal(0.3333m, PurchasePreviousCost.InLineUnit(10m / 30m, 1m));
    }

    [Fact]
    public void Previous_cost_migration_is_additive_and_shared()
    {
        Assert.Equal("087_PurchasePreviousCost", XtraPOS.Api.Data.Migrations.MigrationRunner.PurchasePreviousCostMigrationId);
        Assert.Equal("090_CentralPurchasePreviousCost", XtraPOS.Api.Data.Central.CentralMigrationRunner.PurchasePreviousCostMigrationId);
        using var stream = typeof(PurchasePreviousCost).Assembly.GetManifestResourceStream("XtraPOS.Api.Data.Shared.PurchasePreviousCost.sql");
        Assert.NotNull(stream);
        var sql = new StreamReader(stream!).ReadToEnd();
        Assert.Contains("ADD PreviousCost decimal(19, 4) NULL", sql);
        Assert.DoesNotContain("DROP", sql, StringComparison.OrdinalIgnoreCase);
    }
}
