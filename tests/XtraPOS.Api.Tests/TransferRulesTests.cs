using XtraPOS.Api.Catalog;
using XtraPOS.Api.Transfers;
using Xunit;

namespace XtraPOS.Api.Tests;

public sealed class TransferRulesTests
{
    private static readonly Guid From = Guid.NewGuid();
    private static readonly Guid To = Guid.NewGuid();
    private static readonly Guid Unit = Guid.NewGuid();
    private static readonly Guid Loose = Guid.NewGuid();

    private static TransferLineState Box(decimal quantity, decimal? received = null) =>
        new(Guid.NewGuid(), Unit, "U1", 12m, quantity, received);

    private static TransferLineState Piece(decimal quantity, decimal? received = null) =>
        new(Guid.NewGuid(), Loose, "S1", 1m, quantity, received);

    [Fact]
    public void CleanLines_RejectsDuplicatesZeroAndTooManyDecimals()
    {
        var item = Guid.NewGuid();
        Assert.Single(TransferRules.CleanLines([new(item, 2m)]));
        Assert.Throws<TransferException>(() => TransferRules.CleanLines([new(item, 1m), new(item, 2m)]));
        Assert.Throws<TransferException>(() => TransferRules.CleanLines([new(item, 0m)]));
        Assert.Throws<TransferException>(() => TransferRules.CleanLines([new(item, -1m)]));
        Assert.Throws<TransferException>(() => TransferRules.CleanLines([new(item, 1.00001m)]));
        Assert.Throws<TransferException>(() => TransferRules.CleanLines([new(Guid.Empty, 1m)]));
        Assert.Empty(TransferRules.CleanLines(null));
    }

    [Fact]
    public void CheckBranches_NeedsTwoDifferentBranches()
    {
        TransferRules.CheckBranches(From, To);
        Assert.Throws<TransferException>(() => TransferRules.CheckBranches(From, From));
        Assert.Throws<TransferException>(() => TransferRules.CheckBranches(Guid.Empty, To));
        Assert.Throws<TransferException>(() => TransferRules.CheckBranches(From, Guid.Empty));
    }

    [Fact]
    public void Send_WithoutReceipt_MovesBothSidesOnTheStockOwner()
    {
        var plans = TransferRules.PlanSend(From, To, [Box(2m), Piece(5m)], requiresReceipt: false);

        Assert.Equal(4, plans.Count);
        var boxOut = Assert.Single(plans, plan => plan.BranchId == From && plan.ItemId == Unit);
        Assert.Equal(StockSourceTypes.TransferOut, boxOut.SourceType);
        Assert.Equal(-24m, boxOut.QuantityDelta);
        var boxIn = Assert.Single(plans, plan => plan.BranchId == To && plan.ItemId == Unit);
        Assert.Equal(StockSourceTypes.TransferIn, boxIn.SourceType);
        Assert.Equal(24m, boxIn.QuantityDelta);
        Assert.Equal(-5m, Assert.Single(plans, plan => plan.BranchId == From && plan.ItemId == Loose).QuantityDelta);
        Assert.Equal(5m, Assert.Single(plans, plan => plan.BranchId == To && plan.ItemId == Loose).QuantityDelta);
    }

    [Fact]
    public void Send_WithReceipt_OnlyTakesFromTheSender()
    {
        var plans = TransferRules.PlanSend(From, To, [Box(1m), Piece(3m)], requiresReceipt: true);

        Assert.All(plans, plan => Assert.Equal(From, plan.BranchId));
        Assert.All(plans, plan => Assert.Equal(StockSourceTypes.TransferOut, plan.SourceType));
        Assert.Equal(-15m, plans.Sum(plan => plan.QuantityDelta));
    }

    [Fact]
    public void Receive_AddsWhatArrived_AndSkipsZero()
    {
        var plans = TransferRules.PlanReceive(To, [Box(2m, 1m), Piece(5m, 0m), Piece(4m)]);

        Assert.Equal(2, plans.Count);
        Assert.Equal(12m, plans[0].QuantityDelta);
        Assert.Equal(4m, plans[1].QuantityDelta);
        Assert.All(plans, plan => Assert.Equal(StockSourceTypes.TransferIn, plan.SourceType));
    }

    [Fact]
    public void Reverse_UndoesEverythingThatWasApplied()
    {
        var applied = TransferRules.PlanSend(From, To, [Box(2m), Piece(5m)], requiresReceipt: false);
        var reversed = TransferRules.PlanReverse(applied);

        Assert.Equal(applied.Count, reversed.Count);
        Assert.All(reversed, plan => Assert.Equal(StockSourceTypes.TransferReversal, plan.SourceType));
        Assert.Equal(0m, applied.Concat(reversed).Where(plan => plan.BranchId == From).Sum(plan => plan.QuantityDelta));
        Assert.Equal(0m, applied.Concat(reversed).Where(plan => plan.BranchId == To).Sum(plan => plan.QuantityDelta));
    }

    [Fact]
    public void Received_DefaultsToSent_AndRejectsNegativeOrUnknownLines()
    {
        var first = Piece(5m);
        var second = Box(2m);
        var received = TransferRules.CleanReceived([first, second], [(first.LineId, 3m)]);

        Assert.Equal(3m, received[first.LineId]);
        Assert.Equal(2m, received[second.LineId]);
        Assert.Throws<TransferException>(() => TransferRules.CleanReceived([first], [(first.LineId, -1m)]));
        Assert.Throws<TransferException>(() => TransferRules.CleanReceived([first], [(Guid.NewGuid(), 1m)]));
    }

    [Fact]
    public void Difference_AndQuantitiesInTheSellableUnit()
    {
        Assert.True(TransferRules.HasDifference([Piece(5m, 4m)]));
        Assert.False(TransferRules.HasDifference([Piece(5m, 5m), Piece(2m)]));
        Assert.Equal(36m, TransferRules.OwnerQuantity(3m, 12m));
        Assert.Equal(2.5m, TransferRules.SellableQuantity(30m, 12m));
        Assert.Equal("مثبتة", TransferRules.StatusText(TransferStatuses.Received, false));
        Assert.Equal("مستلمة", TransferRules.StatusText(TransferStatuses.Received, true));
        Assert.Equal("مرسلة، بانتظار الاستلام", TransferRules.StatusText(TransferStatuses.InTransit, true));
    }

    [Fact]
    public void Receipt_OnlyFromTheChosenPoint_NoManagerException()
    {
        var store = Guid.NewGuid();
        var shop = Guid.NewGuid();
        Assert.Null(TransferRules.ReceiveProblem(store, 5, "كاونتر 5", store, 5));
        Assert.Contains("كاونتر 5 (5)", TransferRules.ReceiveProblem(store, 5, "كاونتر 5", store, 6));
        Assert.NotNull(TransferRules.ReceiveProblem(store, 5, "كاونتر 5", shop, 5));
        Assert.NotNull(TransferRules.ReceiveProblem(store, 5, null, store, 0));
        // تحويل قديم بلا نقطة: أي نقطة في الفرع المستلِم، ولا أحد من فرع آخر.
        Assert.Null(TransferRules.ReceiveProblem(store, null, null, store, 6));
        Assert.NotNull(TransferRules.ReceiveProblem(store, null, null, shop, 1));
        Assert.Equal("076_CentralStockTransferPoint", XtraPOS.Api.Data.Central.CentralMigrationRunner.StockTransferPointMigrationId);
        Assert.NotNull(typeof(TransferRules).Assembly.GetManifestResourceStream("XtraPOS.Api.Data.Central.Migrations.076_CentralStockTransferPoint.sql"));
    }
}
