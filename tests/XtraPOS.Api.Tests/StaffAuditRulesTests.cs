using XtraPOS.Api.Audit;
using Xunit;

namespace XtraPOS.Api.Tests;

/// <summary>أمثلة «دليل التدقيق المالي وتقييم الموظفين» (الصفحتان 3 و4) بأرقامها.</summary>
public sealed class StaffAuditRulesTests
{
    private static IEnumerable<StaffAuditCheckFacts> Checks(string item, int matched, int failed, int notApplicable = 0, int pending = 0, bool responsible = true)
    {
        for (var i = 0; i < matched; i++) yield return new(item, StaffAuditRules.Matched, false, false, null, null);
        for (var i = 0; i < failed; i++) yield return new(item, StaffAuditRules.Mismatch, responsible, false, null, null);
        for (var i = 0; i < notApplicable; i++) yield return new(item, StaffAuditRules.NotApplicable, false, false, null, null);
        for (var i = 0; i < pending; i++) yield return new(item, StaffAuditRules.Inquiry, false, false, null, null);
    }

    [Fact]
    public void EveryRoleCardWeighsOneHundred()
    {
        Assert.Equal(4, StaffAuditRules.Roles.Count);
        Assert.All(StaffAuditRules.Roles, role => Assert.Equal(100, role.Items.Sum(item => item.Weight)));
    }

    [Fact]
    public void SalesExampleScoresNinetyThree()
    {
        var checks = Checks("SaleRecording", 9, 1).Concat(Checks("DrawerCustody", 5, 0)).Concat(Checks("CreditCollection", 4, 1))
            .Concat(Checks("Returns", 3, 0)).Concat(Checks("PriceDiscount", 2, 0));
        var score = StaffAuditRules.Score("Sales", checks);
        Assert.Equal(93.0m, score.Score);
        Assert.Equal("جيد جداً", score.Grade);
        Assert.Equal(StaffAuditRules.StateFinal, score.State);
        Assert.Equal(25, score.Required);
        Assert.Equal(23, score.Matched);
        Assert.Equal(100m, score.Coverage);
    }

    [Fact]
    public void OtherRoleExamplesMatchTheGuide()
    {
        var store = Checks("StockCount", 4, 1).Concat(Checks("PurchaseReceipt", 2, 0)).Concat(Checks("StockTransfer", 4, 1))
            .Concat(Checks("DamageReturn", 1, 0)).Concat(Checks("StockAdjust", 1, 0));
        Assert.Equal(90.0m, StaffAuditRules.Score("Store", store).Score);

        var cashier = Checks("TransferReceipt", 3, 0).Concat(Checks("SupplierPayments", 4, 1)).Concat(Checks("SafeCustody", 1, 0))
            .Concat(Checks("DepositHandover", 1, 0)).Concat(Checks("ReversalsDocs", 1, 0));
        var cashierScore = StaffAuditRules.Score("Cashier", cashier);
        Assert.Equal(95.0m, cashierScore.Score);
        Assert.Equal("ممتاز", cashierScore.Grade);

        var finance = Checks("FundsReconciliation", 4, 1).Concat(Checks("ReceivablesApprovals", 3, 1)).Concat(Checks("ProfitStock", 1, 0))
            .Concat(Checks("VarianceFollowUp", 1, 0)).Concat(Checks("PermissionsClosing", 1, 1));
        // الترتيب في الدليل: الأموال 20، الذمم 15، الربح 20، المتابعة 15، الصلاحيات 10 = 80.
        var financeScore = StaffAuditRules.Score("Finance", finance);
        Assert.Equal(80.0m, financeScore.Score);
        Assert.Equal("جيد", financeScore.Grade);
    }

    [Fact]
    public void NotApplicableItemIsExcludedAndRoundedOnce()
    {
        var checks = Checks("SaleRecording", 9, 1).Concat(Checks("DrawerCustody", 5, 0)).Concat(Checks("CreditCollection", 0, 0, notApplicable: 1))
            .Concat(Checks("Returns", 3, 0)).Concat(Checks("PriceDiscount", 2, 0));
        var score = StaffAuditRules.Score("Sales", checks);
        Assert.Equal(96.3m, score.Score);
        Assert.Equal(80, score.CountedWeight);
        Assert.Equal(StaffAuditRules.StateFinal, score.State);
    }

    [Fact]
    public void MissingItemOrPendingCheckKeepsTheResultPreliminary()
    {
        var missing = StaffAuditRules.Score("Sales", Checks("SaleRecording", 5, 0));
        Assert.Equal(100.0m, missing.Score);
        Assert.Equal(StaffAuditRules.StatePreliminary, missing.State);

        var none = StaffAuditRules.Score("Sales", Checks("SaleRecording", 0, 0, pending: 2));
        Assert.Null(none.Score);
        Assert.Equal(StaffAuditRules.StateNoScore, none.State);
        Assert.Equal(0m, none.Coverage);
    }

    [Fact]
    public void MismatchWithoutProvenResponsibilityIsNotDeducted()
    {
        var checks = Checks("SaleRecording", 4, 1, responsible: false);
        var score = StaffAuditRules.Score("Sales", checks);
        var item = score.Items.Single(row => row.Code == "SaleRecording");
        Assert.Equal(4, item.Decided);
        Assert.Equal(30m, item.Points);
        Assert.Equal(1, item.Pending);
        Assert.Equal(80m, score.Coverage);
    }

    [Fact]
    public void ShortageAndExcessAreSummedSeparately()
    {
        StaffAuditCheckFacts[] checks =
        [
            new("DrawerCustody", StaffAuditRules.Mismatch, true, true, 2750m, 2650m),
            new("DrawerCustody", StaffAuditRules.Mismatch, true, false, 500m, 700m),
            new("DrawerCustody", StaffAuditRules.Matched, false, false, 100m, 100m),
        ];
        var score = StaffAuditRules.Score("Sales", checks);
        Assert.Equal(100m, score.Shortage);
        Assert.Equal(200m, score.Excess);
        Assert.Equal(1, score.SevereCount);
        Assert.Equal(-100m, StaffAuditRules.Difference(2750m, 2650m));
    }

    [Theory]
    [InlineData(95, "ممتاز")]
    [InlineData(94.9, "جيد جداً")]
    [InlineData(80, "جيد")]
    [InlineData(70, "يحتاج تحسيناً")]
    [InlineData(69.9, "يحتاج مراجعة مكثفة")]
    public void GradesFollowTheTable(double score, string grade) =>
        Assert.Equal(grade, StaffAuditRules.Grade((decimal)score).Grade);

    [Fact]
    public void ValidationNeedsReasonsForProblemsAndNotApplicable()
    {
        Assert.NotNull(StaffAuditRules.Validate("Sales", "SaleRecording", StaffAuditRules.Mismatch, " ", null, null, null));
        Assert.NotNull(StaffAuditRules.Validate("Sales", "SaleRecording", StaffAuditRules.NotApplicable, null, null, null, null));
        Assert.NotNull(StaffAuditRules.Validate("Sales", "StockCount", StaffAuditRules.Matched, null, null, null, null));
        Assert.NotNull(StaffAuditRules.Validate("Sales", "SaleRecording", StaffAuditRules.Matched, null, "Other", null, null));
        Assert.Null(StaffAuditRules.Validate("Sales", "SaleRecording", StaffAuditRules.Matched, null, null, 5m, 5m));
        Assert.Null(StaffAuditRules.Validate("Store", "StockCount", StaffAuditRules.Mismatch, "نقص 3 قطع", StaffAuditRules.FollowUpReferred, 100m, 97m));
    }

    [Fact]
    public void HistoryRecordsOnlyChangedFields()
    {
        var before = new Dictionary<string, object?> { ["Status"] = "Inquiry", ["Actual"] = 700m, ["Note"] = "x" };
        var after = new Dictionary<string, object?> { ["Status"] = "Matched", ["Actual"] = 700.0000m, ["Note"] = "x" };
        var changes = StaffAuditService.Changes(before, after);
        Assert.Single(changes);
        Assert.Equal("Inquiry", changes["Status"].From);
        Assert.Equal("Matched", changes["Status"].To);
        Assert.Equal(3, StaffAuditService.Changes(null, after).Count);
    }

    [Fact]
    public void MonthParsesOrFallsBackToThisMonth()
    {
        Assert.Equal(new DateOnly(2026, 12, 1), StaffAuditService.ParseMonth("2026-12"));
        Assert.Equal(1, StaffAuditService.ParseMonth("bad").Day);
    }
}
