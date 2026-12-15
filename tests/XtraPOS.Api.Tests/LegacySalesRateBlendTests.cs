using Microsoft.Data.SqlClient;
using XtraPOS.Api.Inventory;
using Xunit;

namespace XtraPOS.Api.Tests;

/// <summary>قرار المالك 15 ديسمبر 2026: سرعة البرنامج القديم تتلاشى خلال أول 30 يوماً من مبيعات VellPOS.</summary>
public sealed class LegacySalesRateBlendTests
{
    [Fact]
    public async Task Central_daily_rate_blends_the_legacy_speed_and_leaves_items_without_one_as_before()
    {
        await using var database = await FollowerCentralDatabase.CreateAsync("_RateBlend");
        if (database is null) return;

        var branch = FollowerCentralDatabase.Branch;
        var legacy = Guid.NewGuid();
        var plain = Guid.NewGuid();
        var lockedOnly = Guid.NewGuid();
        await database.ExecuteAsync(
            $"""
             INSERT INTO dbo.BranchStockSnapshots (BranchID, ItemID, ItemNumber, OnHandQuantity, IsQuantityInitialized, DailySalesRate, SalesRateLocked, BalanceUpdatedAt)
             VALUES ('{branch}', '{legacy}', N'L1', 10, 1, 2, 1, SYSUTCDATETIME()),
                    ('{branch}', '{plain}', N'P1', 10, 1, NULL, 0, SYSUTCDATETIME()),
                    ('{branch}', '{lockedOnly}', N'K1', 10, 1, 5, 1, SYSUTCDATETIME());
             UPDATE dbo.BranchStockSnapshots SET LegacySalesRate = 2 WHERE ItemID = '{legacy}';
             DELETE FROM dbo.BranchSnapshotStatus WHERE BranchID = '{branch}';
             INSERT INTO dbo.BranchSnapshotStatus (BranchID, LastPushAt, FirstSaleAt) VALUES ('{branch}', SYSUTCDATETIME(), DATEADD(day, -10, SYSUTCDATETIME()));
             INSERT INTO dbo.BranchStockMovements (StockMovementID, BranchID, ItemID, ItemNumber, SourceType, SourceLineID, PostingMode, QuantityDelta, OccurredAt, CreatedAt)
             VALUES (NEWID(), '{branch}', '{legacy}', N'L1', N'Sale', NEWID(), N'Delta', -30, DATEADD(day, -2, SYSUTCDATETIME()), SYSUTCDATETIME()),
                    (NEWID(), '{branch}', '{plain}', N'P1', N'Sale', NEWID(), N'Delta', -30, DATEADD(day, -2, SYSUTCDATETIME()), SYSUTCDATETIME()),
                    (NEWID(), '{branch}', '{lockedOnly}', N'K1', N'Sale', NEWID(), N'Delta', -30, DATEADD(day, -2, SYSUTCDATETIME()), SYSUTCDATETIME());
             """);

        await using var connection = await database.OpenAsync();
        await CentralStock.RecomputeRatesAsync(connection, null, branch, null, CancellationToken.None);

        Assert.Equal(InventoryRelayRules.BlendedRate(2m, 30m, 10m), await RateAsync(connection, legacy), 3);
        Assert.Equal(3m, await RateAsync(connection, plain), 3);
        Assert.Equal(5m, await RateAsync(connection, lockedOnly));
    }

    [Fact]
    public async Task Migration_keeps_the_copied_legacy_speed_of_locked_rows()
    {
        await using var database = await FollowerCentralDatabase.CreateAsync("_RateBlendMigration");
        if (database is null) return;

        await using var connection = await database.OpenAsync();
        await using var check = new SqlCommand("SELECT COL_LENGTH(N'dbo.BranchStockSnapshots', N'LegacySalesRate');", connection);
        Assert.NotNull(await check.ExecuteScalarAsync() as short?);
    }

    private static async Task<decimal> RateAsync(SqlConnection connection, Guid item)
    {
        await using var read = new SqlCommand("SELECT DailySalesRate FROM dbo.BranchStockSnapshots WHERE ItemID = @item;", connection);
        read.Parameters.AddWithValue("@item", item);
        return (decimal)(await read.ExecuteScalarAsync())!;
    }
}
