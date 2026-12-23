using XtraPOS.Api.Sales;
using XtraPOS.Api.Security;
using Xunit;

namespace XtraPOS.Api.Tests;

public sealed class CashExpenseRulesTests
{
    [Theory]
    [InlineData(null, "أدخل مبلغ النفقة.")]
    [InlineData("0", "أدخل مبلغ النفقة.")]
    [InlineData("-3", "أدخل مبلغ النفقة.")]
    [InlineData("12.345", "المبلغ لا يتجاوز منزلتين عشريتين.")]
    [InlineData("2000000", "المبلغ كبير جداً. تحقق منه.")]
    [InlineData("12.5", null)]
    public void CheckAmount(string? amount, string? expected)
    {
        decimal? value = amount is null ? null : decimal.Parse(amount, System.Globalization.CultureInfo.InvariantCulture);
        Assert.Equal(expected, CashExpenseService.CheckAmount(value));
    }

    [Fact]
    public void CleanName_CollapsesSpacesAndLimitsLength()
    {
        Assert.Equal("ايجار الفرع الاول", CashExpenseService.CleanName("  ايجار   الفرع\tالاول "));
        Assert.Equal("", CashExpenseService.CleanName(null));
        Assert.Equal(CashExpenseService.MaxNameLength, CashExpenseService.CleanName(new string('a', 150)).Length);
    }

    [Fact]
    public void CleanNote_EmptyBecomesNull()
    {
        Assert.Null(CashExpenseService.CleanNote("   "));
        Assert.Equal("فاتورة", CashExpenseService.CleanNote(" فاتورة "));
    }

    [Fact]
    public void TransferReasons_HideSalaryAdvanceFromCashier()
    {
        var rows = new[] { (Guid.NewGuid(), "ضيافة"), (CashExpenseService.SalaryAdvanceDestinationId, CashExpenseService.SalaryAdvanceDestinationName) };
        Assert.Equal(["ضيافة"], CashExpenseService.ReasonNames(rows, seesSalaryAdvance: false));
        Assert.Equal(["ضيافة", "سلفة على الراتب الشهري"], CashExpenseService.ReasonNames(rows, seesSalaryAdvance: true));
    }

    [Fact]
    public void Migration_SeedsLegacyDestinations_AndBothRunnersUseIt()
    {
        var assembly = typeof(CashExpenseService).Assembly;
        using var stream = assembly.GetManifestResourceStream("XtraPOS.Api.Data.Shared.CashExpenses.sql");
        Assert.NotNull(stream);
        var sql = new StreamReader(stream!).ReadToEnd();
        Assert.Contains("N'منظفات', 1", sql);
        Assert.Contains("N'مسحوبات شاربل'", sql);
        Assert.Contains("CashDrawer.Expense", sql);
        Assert.Contains("CashDrawer.ViewExpected", sql);
    }

    [Fact]
    public void Migration_AllowsNegativeExpectedAmount_ButNotNegativeCount()
    {
        var assembly = typeof(CashExpenseService).Assembly;
        using var stream = assembly.GetManifestResourceStream("XtraPOS.Api.Data.Shared.CashDrawerExpectedNegative.sql");
        Assert.NotNull(stream);
        var sql = new StreamReader(stream!).ReadToEnd();
        Assert.Contains("DROP CONSTRAINT CK_CashDrawerCounts_Amounts", sql);
        Assert.Contains("CHECK (CountedAmount >= 0);", sql);
        Assert.DoesNotContain("CHECK (CountedAmount >= 0 AND ExpectedAmount", sql);
    }

    [Theory]
    [InlineData("سلفة على الراتب الشهري", true)]
    [InlineData("سلفة", true)]
    [InlineData("السلف", true)]
    [InlineData("سلفه علي الراتب", true)]
    [InlineData("سلفة محمد", false)]
    [InlineData("الراتب الشهري", false)]
    [InlineData("منظفات", false)]
    public void SalaryAdvanceName_IsRecognisedHoweverItIsWritten(string name, bool expected) =>
        Assert.Equal(expected, CashExpenseService.IsSalaryAdvanceName(name));

    [Fact]
    public void SalaryAdvance_IsShownToManagerAndSupervisorOnly()
    {
        static CurrentUserResponse User(string role) => new() { Roles = [new RoleInfo(role, role)], Permissions = [PermissionCodes.CashDrawerExpense] };
        Assert.True(CashExpenseService.MaySeeSalaryAdvance(User(RoleCodes.Admin)));
        Assert.True(CashExpenseService.MaySeeSalaryAdvance(User(RoleCodes.Supervisor)));
        Assert.False(CashExpenseService.MaySeeSalaryAdvance(User(RoleCodes.User)));
        Assert.False(CashExpenseService.MaySeeSalaryAdvance(null));
        Assert.True(CashExpenseService.MayAddDestination(User(RoleCodes.Admin)));
        Assert.True(CashExpenseService.MayAddDestination(User(RoleCodes.Supervisor)));
        Assert.False(CashExpenseService.MayAddDestination(User(RoleCodes.User)));
    }

    [Fact]
    public void SalaryAdvanceDestination_IsFixedOnBothDatabases_AndCountsAsWages()
    {
        using var stream = typeof(CashExpenseService).Assembly.GetManifestResourceStream("XtraPOS.Api.Data.Shared.SalaryAdvanceDestination.sql");
        Assert.NotNull(stream);
        var sql = new StreamReader(stream!).ReadToEnd();
        Assert.Contains(CashExpenseService.SalaryAdvanceDestinationId.ToString().ToUpperInvariant(), sql);
        Assert.Contains($"N'{CashExpenseService.SalaryAdvanceDestinationName}'", sql);
        Assert.Equal("088_SalaryAdvanceDestination", XtraPOS.Api.Data.Migrations.MigrationRunner.SalaryAdvanceDestinationMigrationId);
        Assert.Equal("091_CentralSalaryAdvanceDestination", XtraPOS.Api.Data.Central.CentralMigrationRunner.SalaryAdvanceDestinationMigrationId);
        Assert.Equal(VariableCostRules.Wages, VariableCostRules.CategoryOfExpense(CashExpenseService.SalaryAdvanceDestinationName));
    }

    [Fact]
    public void ReversalNote_PrefixesTheReason()
    {
        Assert.Equal("عكس نفقة", CashExpenseReviewService.ReversalNote("  "));
        Assert.Equal("عكس نفقة: سُجلت مرتين", CashExpenseReviewService.ReversalNote(" سُجلت مرتين "));
        Assert.Equal(CashExpenseService.MaxNoteLength, CashExpenseReviewService.ReversalNote(new string('x', 400)).Length);
    }

    [Fact]
    public void Summary_NetsReversalsToZero_AndStatusFilterSeparatesThem()
    {
        var at = new DateTime(2026, 12, 15, 8, 0, 0, DateTimeKind.Utc);
        CashExpenseReviewItem Item(Guid id, decimal amount, Guid? reversalOf, Guid? reversedBy) =>
            new(id, Guid.Empty, "الفرع", 1, "الصندوق", Guid.Empty, "منظفات", amount, null, Guid.Empty, "شادي", at, true, reversalOf, reversedBy, null, null);
        var original = Guid.NewGuid();
        var reversal = Guid.NewGuid();
        var items = new[]
        {
            Item(original, 40m, null, reversal),
            Item(reversal, -40m, original, null),
            Item(Guid.NewGuid(), 25m, null, null),
        };
        var summary = CashExpenseReviewService.Summarize(items);
        Assert.Equal(2, summary.Count);
        Assert.Equal(65m, summary.Total);
        Assert.Equal(1, summary.ReversedCount);
        Assert.Equal(40m, summary.Reversed);
        Assert.Equal(25m, summary.Net);
        Assert.Single(items, item => CashExpenseReviewService.MatchesStatus(item, CashExpenseReviewService.StatusActive));
        Assert.Single(items, item => CashExpenseReviewService.MatchesStatus(item, CashExpenseReviewService.StatusReversed));
        Assert.Single(items, item => CashExpenseReviewService.MatchesStatus(item, CashExpenseReviewService.StatusReversal));
        Assert.Equal(3, items.Count(item => CashExpenseReviewService.MatchesStatus(item, null)));
    }

    [Fact]
    public void ReviewPeriod_DefaultsToOneDay_AndSwapsReversedDates()
    {
        var (from, to) = XtraPOS.Api.Endpoints.CashExpenseReviewEndpoints.Days(null, null);
        Assert.Equal(from, to);
        var (start, end) = XtraPOS.Api.Endpoints.CashExpenseReviewEndpoints.Days(new DateOnly(2026, 12, 15), new DateOnly(2026, 12, 1));
        Assert.Equal(new DateOnly(2026, 12, 1), start);
        Assert.Equal(new DateOnly(2026, 12, 15), end);
    }

    [Fact]
    public void ReversalMigration_AllowsNegativeOnlyForReversals_OnBothDatabases()
    {
        var assembly = typeof(CashExpenseService).Assembly;
        using var stream = assembly.GetManifestResourceStream("XtraPOS.Api.Data.Shared.CashExpenseReversals.sql");
        Assert.NotNull(stream);
        var sql = new StreamReader(stream!).ReadToEnd();
        Assert.Contains("ADD ReversalOfExpenseID uniqueidentifier NULL", sql);
        Assert.Contains("CHECK (Amount <> 0 AND (Amount > 0 OR ReversalOfExpenseID IS NOT NULL))", sql);
        Assert.Contains("UX_CashExpenses_ReversalOf", sql);
        Assert.Equal("076_CashExpenseReversals", XtraPOS.Api.Data.Migrations.MigrationRunner.CashExpenseReversalsMigrationId);
        Assert.Equal("069_CentralCashExpenseReversals", XtraPOS.Api.Data.Central.CentralMigrationRunner.CashExpenseReversalsMigrationId);
    }
}
