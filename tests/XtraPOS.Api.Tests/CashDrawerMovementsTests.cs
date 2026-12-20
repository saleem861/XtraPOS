using XtraPOS.Api.Sales;
using Xunit;

namespace XtraPOS.Api.Tests;

public sealed class CashDrawerMovementsTests
{
    private static CashDrawerMovementItem Move(string kind, string direction, decimal amount, bool counted = true, string status = "Active") =>
        new("m" + Guid.NewGuid(), kind, direction, DateTime.UtcNow, amount, counted, "الخليل", 1, "الصندوق", "", null, "شادي", status, null, Guid.NewGuid(), false);

    [Fact]
    public void Summary_CountsOnlyWhatTouchesTheDrawer()
    {
        var items = new[]
        {
            Move(CashDrawerMovementsService.KindTransfer, "Out", -300m, status: "Pending"),
            Move(CashDrawerMovementsService.KindTransfer, "In", 120m, status: "Accepted"),
            Move(CashDrawerMovementsService.KindTransfer, "In", 80m, counted: false, status: "Pending"),
            Move(CashDrawerMovementsService.KindExpense, "Out", -25m, status: "Reversed"),
            Move(CashDrawerMovementsService.KindExpense, "Out", 25m, status: "Reversal"),
            Move(CashDrawerMovementsService.KindBudget, "Out", -500m),
        };

        var summary = CashDrawerMovementsService.Summarize(items);

        Assert.Equal(6, summary.Count);
        Assert.Equal(120m, summary.TransfersIn);
        Assert.Equal(300m, summary.TransfersOut);
        Assert.Equal(0m, summary.Expenses);
        Assert.Equal(500m, summary.Budgets);
        Assert.Equal(145m, summary.TotalIn);
        Assert.Equal(825m, summary.TotalOut);
        Assert.Equal(-680m, summary.Net);
        Assert.Equal(2, summary.Pending);
    }

    [Fact]
    public void Summary_ReceiptsNetIsInfoOnly_TotalsUnchanged()
    {
        var items = new[]
        {
            Move(CashDrawerMovementsService.KindTransfer, "Out", -1000m) with { Receipts = -400m },
            Move(CashDrawerMovementsService.KindTransfer, "In", 300m, status: "Accepted") with { Receipts = 100m },
            Move(CashDrawerMovementsService.KindTransfer, "In", 50m, counted: false, status: "Pending") with { Receipts = 50m },
            Move(CashDrawerMovementsService.KindBudget, "Out", -200m) with { Receipts = -150m },
        };

        var summary = CashDrawerMovementsService.Summarize(items);

        Assert.Equal(-900m, summary.Net);
        Assert.Equal(-450m, summary.ReceiptsNet);
    }

    [Fact]
    public void CashRows_ReceiptsColumnOptional()
    {
        var without = CashDrawerMovementsService.CashRowsSql("CashBudgets", "BudgetID", "PaidAt", "N'Budget'", "ReversalOfBudgetID");
        var with = CashDrawerMovementsService.CashRowsSql("CashBudgets", "BudgetID", "PaidAt", "N'Budget'", "ReversalOfBudgetID", "e.ReceiptsAmount");
        Assert.Contains("CAST(0 AS decimal(19, 4))", without);
        Assert.DoesNotContain("ReceiptsAmount", without);
        Assert.Contains("-e.ReceiptsAmount", with);
    }

    [Fact]
    public void StatusAndKindTexts()
    {
        Assert.Equal("بانتظار الاستقبال", CashDrawerMovementsService.StatusText(Move("Transfer", "Out", -1m, status: "Pending")));
        Assert.Equal("رفضته النقطة", CashDrawerMovementsService.StatusText(Move("Transfer", "In", 1m, false, "Rejected")));
        Assert.Equal("قيد عكس", CashDrawerMovementsService.StatusText(Move("Budget", "Out", 1m, status: "Reversal")));
        Assert.Equal("تحويل وارد", CashDrawerMovementsService.KindText(Move("Transfer", "In", 1m)));
        Assert.Equal("نفقة", CashDrawerMovementsService.KindText(Move("Expense", "Out", -1m)));
    }

    [Fact]
    public void CashRows_FilterByStationSetAndPeriod_NoSales()
    {
        var sql = CashDrawerMovementsService.CashRowsSql("CashExpenses", "ExpenseID", "SpentAt", "N'Expense'", "ReversalOfExpenseID");
        Assert.Contains("e.POSStationID IN (SELECT StationID FROM @stations)", sql);
        Assert.Contains("e.SpentAt >= @start AND e.SpentAt < @end", sql);
        Assert.Contains("r.ReversalOfExpenseID = e.ExpenseID", sql);
        Assert.DoesNotContain("Sales", sql);
    }
}
