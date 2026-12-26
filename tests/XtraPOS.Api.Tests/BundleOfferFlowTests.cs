using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using XtraPOS.Api.Catalog;
using XtraPOS.Api.Credit;
using XtraPOS.Api.Data;
using XtraPOS.Api.Inventory;
using XtraPOS.Api.Offers;
using XtraPOS.Api.Sales;
using XtraPOS.Api.Security;
using XtraPOS.Api.Sync;
using XtraPOS.Api.Targets;
using Xunit;

namespace XtraPOS.Api.Tests;

/// <summary>«العروض والحزم» على قاعدة حقيقية: الضبط، البيع نقداً وبالدين ودون اتصال والمرتجع، والتقرير والأهداف والترحيل.</summary>
[Collection("MigrationGate")]
public sealed class BundleOfferFlowTests
{
    private static readonly Guid Kilo = Guid.Parse("70000000-0000-4000-8000-0000000000c1");
    private static readonly Guid Ounce = Guid.Parse("70000000-0000-4000-8000-0000000000c2");
    private static readonly Guid Charcoal = Guid.Parse("70000000-0000-4000-8000-0000000000c3");
    private static readonly Guid Water = Guid.Parse("70000000-0000-4000-8000-0000000000c4");
    private static readonly PosDeviceContext Actor = FollowerCentralDatabase.Actor;
    private static readonly CancellationToken None = CancellationToken.None;

    private sealed record Shop(FollowerCentralDatabase Central, BundleOffersService Offers, SalesTargetsService Targets, CheckoutService Checkout) : IAsyncDisposable
    {
        public ValueTask DisposeAsync() => Central.DisposeAsync();
    }

    private static async Task<Shop?> ShopAsync(string suffix)
    {
        var central = await FollowerCentralDatabase.CreateAsync("Offers" + suffix);
        if (central is null) return null;
        await central.ExecuteAsync(
            $"""
             INSERT INTO dbo.Items (ItemID, ItemNumber, ItemName, IsActive, IsProhibited, IsPublishedOnline, CreatedAt, UpdatedAt) VALUES
                 ('{Kilo}', N'1300', N'معسل كيلو', 1, 0, 0, SYSUTCDATETIME(), SYSUTCDATETIME()),
                 ('{Ounce}', N'1360', N'معسل وقية', 1, 0, 0, SYSUTCDATETIME(), SYSUTCDATETIME()),
                 ('{Charcoal}', N'526', N'فحم نص كيلو', 1, 0, 0, SYSUTCDATETIME(), SYSUTCDATETIME()),
                 ('{Water}', N'7', N'ماء', 1, 0, 0, SYSUTCDATETIME(), SYSUTCDATETIME());
             INSERT INTO dbo.ItemUnits (ItemUnitID, ItemID, UnitsPerPackage, InternalUnitItemID, IsActive, IsBaseUnit, CreatedAt, UpdatedAt) VALUES (NEWID(), '{Kilo}', 4, '{Ounce}', 1, 0, SYSUTCDATETIME(), SYSUTCDATETIME());
             INSERT INTO dbo.ItemPrices (ItemPriceID, ItemID, PriceTypeID, BranchID, Price, IsActive, CreatedAt, UpdatedAt)
             SELECT NEWID(), entry.ItemID, kind.PriceTypeID, NULL, entry.Price, 1, SYSUTCDATETIME(), SYSUTCDATETIME()
             FROM (VALUES (CAST('{Kilo}' AS uniqueidentifier), 180), ('{Ounce}', 40), ('{Charcoal}', 8), ('{Water}', 4)) AS entry (ItemID, Price)
             CROSS JOIN dbo.PriceTypes AS kind WHERE kind.PriceCode = N'Price0';
             INSERT INTO dbo.BranchStockBalances (BranchID, ItemID, OnHandQuantity, IsQuantityInitialized, UnitCost)
             VALUES ('{FollowerCentralDatabase.Branch}', '{Ounce}', 100, 1, 20), ('{FollowerCentralDatabase.Branch}', '{Charcoal}', 100, 1, 5), ('{FollowerCentralDatabase.Branch}', '{Water}', 100, 1, 1);
             INSERT INTO dbo.POSCashSessions (CashSessionID, BusinessID, BranchID, POSStationID, DeviceID, OpenedByUserID, OpenedAt, OpeningCashAmount, Status)
             VALUES (NEWID(), '{FollowerCentralDatabase.Business}', '{FollowerCentralDatabase.Branch}', '{FollowerCentralDatabase.Device}', '{FollowerCentralDatabase.Device}', '{FollowerCentralDatabase.User}', SYSUTCDATETIME(), 0, N'Open');
             """);
        var connections = central.Connections;
        var endpoints = FollowerCentralFlowTests.Endpoints(central);
        var stock = new StockPostingService(connections);
        var inventory = new InventoryCountService(connections, endpoints, stock, new InventoryFinalizeSignal(), NullLogger<InventoryCountService>.Instance);
        var database = new BranchDbContext(new DbContextOptionsBuilder<BranchDbContext>().UseSqlServer(central.ConnectionString).Options);
        return new Shop(
            central,
            new BundleOffersService(connections, endpoints, inventory, NullLogger<BundleOffersService>.Instance),
            new SalesTargetsService(inventory, NullLogger<SalesTargetsService>.Instance),
            new CheckoutService(
                connections, new PricingResolver(connections, endpoints), new VariableValuePricingResolver(connections, endpoints), stock,
                new SalePaymentService(connections), new PermissionService(database)));
    }

    private static CheckoutLine Fixed(Guid item, decimal quantity, decimal price) =>
        new() { CartLineId = Guid.NewGuid(), LineType = "Fixed", ItemId = item, Quantity = quantity, ExpectedUnitPrice = price, ExpectedStockOwnerQuantity = quantity };

    private static CheckoutLine Scale(decimal value) =>
        new() { CartLineId = Guid.NewGuid(), LineType = VariableValuePricing.Mode, EnteredScaleValue = value, Quantity = 1m, ExpectedFinalSellingPrice = value };

    private static Task<CheckoutResult> Sell(Shop shop, decimal total, CheckoutLine[] lines, CheckoutOfferInput[]? offers, Guid? cart = null, OfflineSale? offline = null) =>
        shop.Checkout.CheckoutAsync(
            Actor, cart ?? Guid.NewGuid(), null, lines,
            [new CheckoutPaymentInput { ClientPaymentKey = Guid.NewGuid(), Method = "Cash", Amount = total, TenderedAmount = total }],
            CheckoutFault.None, None, offline: offline, offers: offers);

    private static async Task<Guid> SaveAsync(Shop shop, string name, decimal price, params (decimal Quantity, Guid[] Items)[] parts)
    {
        await shop.Offers.SaveAsync(Actor, new BundleOffersService.OfferRequest
        {
            Name = name,
            Price = price,
            Components = parts.Select(part => new BundleOffersService.ComponentRequest { Quantity = part.Quantity, ItemIds = [.. part.Items] }).ToList(),
        }, true, None);
        return (Guid)(await shop.Central.ScalarAsync($"SELECT OfferID FROM dbo.BundleOffers WHERE OfferName = N'{name}';"))!;
    }

    private static JsonElement Json(object value) => JsonSerializer.SerializeToElement(value, new JsonSerializerOptions(JsonSerializerDefaults.Web));

    [Fact]
    public async Task Bundle_sale_is_discounted_measured_and_counted_toward_targets()
    {
        await using var shop = await ShopAsync("Sale");
        if (shop is null) return;
        var central = shop.Central;
        await central.AsFollowerAsync(async () =>
        {
            var duo = await SaveAsync(shop, "فرنسي وفحم", 40m, (1m, [Ounce]), (1m, [Charcoal]));
            var three = await SaveAsync(shop, "الثلاثة بعشرة", 10m, (3m, [Water]));
            Assert.Equal(2, Json(await shop.Offers.CurrentAsync(Actor, None)).GetProperty("offers").GetArrayLength());

            // معسل بالميزان 45 + فحم 8 = 53 → 40، وثلاث ماء 12 → 10.
            CheckoutLine[] lines = [Scale(45m), Fixed(Charcoal, 1m, 8m), Fixed(Water, 3m, 4m)];
            CheckoutOfferInput[] claimed = [new() { OfferId = duo, Count = 1, Discount = 13m }, new() { OfferId = three, Count = 1, Discount = 2m }];
            var sale = Assert.IsType<CheckoutSucceeded>(await Sell(shop, 50m, lines, claimed)).Sale;
            Assert.Equal(50m, sale.Total);
            Assert.Equal(50m, Convert.ToDecimal(await central.ScalarAsync($"SELECT SUM(LineTotal) FROM dbo.SaleItems WHERE SaleID = '{sale.SaleId}';")));
            Assert.Equal(3, await central.CountAsync($"SELECT COUNT(*) FROM dbo.SaleItems WHERE SaleID = '{sale.SaleId}' AND PriceSource = N'BundleOffer' AND PriceOverrideMode = N'None' AND ResolvedUnitPrice > UnitPrice;"));
            // تكلفة الحزمة 20 + 5، وربح البيعة = 50 − 28.
            Assert.Equal(25m, Convert.ToDecimal(await central.ScalarAsync($"SELECT CostTotal FROM dbo.SaleOffers WHERE SaleID = '{sale.SaleId}' AND OfferID = '{duo}';")));
            Assert.Equal(22m, Convert.ToDecimal(await central.ScalarAsync($"SELECT SUM(LineProfitSnapshot) FROM dbo.SaleItems WHERE SaleID = '{sale.SaleId}';")));

            // بلا عروض في الطلب: السعر العادي. وعرض لا يطابق حساب الخادم: يُرفض لتُحدَّث السلة.
            Assert.Equal(12m, Assert.IsType<CheckoutSucceeded>(await Sell(shop, 12m, [Fixed(Water, 3m, 4m)], null)).Sale.Total);
            foreach (var bad in new CheckoutOfferInput[] { new() { OfferId = three, Count = 1, Discount = 5m }, new() { OfferId = three, Count = 2, Discount = 2m }, new() { OfferId = duo, Count = 1, Discount = 2m } })
            {
                var refused = await Assert.ThrowsAsync<CheckoutException>(() => Sell(shop, 12m - bad.Discount, [Fixed(Water, 3m, 4m)], [bad]));
                Assert.Equal(CheckoutOffers.ChangedCode, refused.Code);
            }

            // مرتجع الحزمة يُخصم من العدد.
            await Sell(shop, 20m, [Fixed(Water, 6m, 4m)], [new() { OfferId = three, Count = 2, Discount = 4m }]);
            Assert.Equal(-10m, Assert.IsType<CheckoutSucceeded>(await Sell(shop, -10m, [Fixed(Water, -3m, 4m)], [new() { OfferId = three, Count = -1, Discount = -2m }])).Sale.Total);

            // التقرير: 3 ماء بيعت 1 + 2 − 1، من 3 فواتير فيها ماء (واحدة بلا عرض).
            var report = Json(await shop.Offers.ReportAsync(Actor, null, null, true, None)).GetProperty("offers").EnumerateArray().Single(entry => entry.GetProperty("offerId").GetGuid() == three);
            var total = report.GetProperty("total");
            Assert.Equal(2, total.GetProperty("count").GetInt32());
            Assert.Equal(20m, total.GetProperty("sales").GetDecimal());
            Assert.Equal(14m, total.GetProperty("profit").GetDecimal());
            Assert.Equal(3, total.GetProperty("chances").GetInt32());
            Assert.Equal(66.7m, total.GetProperty("rate").GetDecimal());
            Assert.Equal("كاشير تابع", report.GetProperty("sellers")[0].GetProperty("name").GetString());
            Assert.Equal(JsonValueKind.Null, Json(await shop.Offers.ReportAsync(Actor, null, null, false, None)).GetProperty("offers")[0].GetProperty("total").GetProperty("profit").ValueKind);

            // الأهداف: عرض واحد، وكل العروض.
            await shop.Targets.SaveTargetAsync(Actor, new SalesTargetsService.TargetRequest { ScopeType = "Employee", UserId = Actor.UserId, Metric = "OfferCount", OfferId = three, TargetValue = 4m }, None);
            await shop.Targets.SaveTargetAsync(Actor, new SalesTargetsService.TargetRequest { ScopeType = "Employee", UserId = Actor.UserId, Metric = "OfferCount", TargetValue = 6m }, None);
            var progress = Json(await shop.Targets.ProgressAsync(Actor, None)).GetProperty("items").EnumerateArray().ToDictionary(entry => entry.GetProperty("label").GetString()!, entry => entry.GetProperty("actual").GetDecimal());
            Assert.Equal(2m, progress["عرض: الثلاثة بعشرة"]);
            Assert.Equal(3m, progress["العروض المبيوعة"]);
            var row = Json(await shop.Targets.ReportAsync(Actor, null, null, None, seeProfit: true)).GetProperty("rows").EnumerateArray().First(entry => entry.GetProperty("label").GetString() == "العروض المبيوعة");
            Assert.Equal(60m, row.GetProperty("offerSales").GetDecimal());
            Assert.Equal(29m, row.GetProperty("offerProfit").GetDecimal());

            // سعر الزبون يساوي سعر الحزمة: تُحسب بخصم صفر. وشاشة لم تُحدَّث لا تذكرها: لا يُرفض بيعها، وتُحسب أيضاً.
            var level = await SaveAsync(shop, "وقية وماء", 44m, (1m, [Ounce]), (1m, [Water]));
            var same = Assert.IsType<CheckoutSucceeded>(await Sell(shop, 44m, [Fixed(Ounce, 1m, 40m), Fixed(Water, 1m, 4m)], [new() { OfferId = level, Count = 1, Discount = 0m }])).Sale;
            Assert.Equal(44m, same.Total);
            Assert.Equal(54m, Assert.IsType<CheckoutSucceeded>(await Sell(shop, 54m, [Fixed(Ounce, 1m, 40m), Fixed(Water, 4m, 4m)], [new() { OfferId = three, Count = 1, Discount = 2m }])).Sale.Total);
            Assert.Equal(2, await central.CountAsync($"SELECT COUNT(*) FROM dbo.SaleOffers WHERE OfferID = '{level}' AND OfferCount = 1 AND DiscountTotal = 0 AND RegularTotal = 44;"));
            progress = Json(await shop.Targets.ProgressAsync(Actor, None)).GetProperty("items").EnumerateArray().ToDictionary(entry => entry.GetProperty("label").GetString()!, entry => entry.GetProperty("actual").GetDecimal());
            Assert.Equal(6m, progress["العروض المبيوعة"]);
        });
    }

    [Fact]
    public async Task Offline_sale_keeps_its_discount_after_the_offer_was_stopped_or_changed()
    {
        await using var shop = await ShopAsync("Offline");
        if (shop is null) return;
        await shop.Central.AsFollowerAsync(async () =>
        {
            var three = await SaveAsync(shop, "الثلاثة بعشرة", 10m, (3m, [Water]));
            await shop.Offers.SetStateAsync(Actor, three, false, false, true, None);
            Assert.Equal(0, Json(await shop.Offers.CurrentAsync(Actor, None)).GetProperty("offers").GetArrayLength());
            CheckoutOfferInput[] claimed = [new() { OfferId = three, Count = 1, Discount = 2m }];
            await Assert.ThrowsAsync<CheckoutException>(() => Sell(shop, 10m, [Fixed(Water, 3m, 4m)], claimed));

            var offline = new OfflineSale(DateTime.UtcNow.AddHours(-2), null, Actor.UserId);
            Assert.Equal(10m, Assert.IsType<CheckoutSucceeded>(await Sell(shop, 10m, [Fixed(Water, 3m, 4m)], claimed, offline: offline)).Sale.Total);

            // تغيّر سعر العرض بعد البيع: الفاتورة تُسجَّل بما قُبض، موزَّعاً على الأسطر.
            await shop.Offers.SaveAsync(Actor, new BundleOffersService.OfferRequest { OfferId = three, Name = "الثلاثة بعشرة", Price = 11m, Components = [new() { Quantity = 3m, ItemIds = [Water] }] }, true, None);
            var cart = Guid.NewGuid();
            var sale = Assert.IsType<CheckoutSucceeded>(await Sell(shop, 18m, [Fixed(Water, 3m, 4m), Fixed(Charcoal, 1m, 8m)], claimed, cart, offline)).Sale;
            Assert.Equal(18m, Convert.ToDecimal(await shop.Central.ScalarAsync($"SELECT SUM(LineTotal) FROM dbo.SaleItems WHERE SaleID = '{sale.SaleId}';")));
            Assert.Equal(1, await shop.Central.CountAsync($"SELECT COUNT(*) FROM dbo.SaleOffers WHERE SaleID = '{sale.SaleId}' AND OfferCount = 1 AND DiscountTotal = 2;"));
            Assert.True(Assert.IsType<CheckoutSucceeded>(await Sell(shop, 18m, [Fixed(Water, 3m, 4m), Fixed(Charcoal, 1m, 8m)], claimed, cart, offline)).Sale.IdempotentReplay);
        });
    }

    [Fact]
    public async Task Credit_sale_takes_the_offer_and_relay_and_branch_copy_carry_it()
    {
        await using var shop = await ShopAsync("Credit");
        if (shop is null) return;
        var central = shop.Central;
        var customer = Guid.NewGuid();
        await central.ExecuteAsync(
            $"""
             INSERT INTO dbo.Permissions (PermissionID, PermissionCode, PermissionName, Module, IsActive, CreatedAt)
             SELECT NEWID(), N'Credit.Create', N'Credit.Create', N'Credit', 1, SYSUTCDATETIME() WHERE NOT EXISTS (SELECT 1 FROM dbo.Permissions WHERE PermissionCode = N'Credit.Create');
             INSERT INTO dbo.RolePermissions (RoleID, PermissionID, GrantedAt)
             SELECT role.RoleID, permission.PermissionID, SYSUTCDATETIME() FROM dbo.Roles AS role CROSS JOIN dbo.Permissions AS permission
             WHERE role.RoleCode = N'Admin' AND permission.PermissionCode = N'Credit.Create'
               AND NOT EXISTS (SELECT 1 FROM dbo.RolePermissions AS existing WHERE existing.RoleID = role.RoleID AND existing.PermissionID = permission.PermissionID);
             INSERT INTO dbo.Customers (CustomerID, BusinessID, Name, IsActive, CreatedAt, UpdatedAt)
             VALUES ('{customer}', '{FollowerCentralDatabase.Business}', N'زبون دين', 1, SYSUTCDATETIME(), SYSUTCDATETIME());
             INSERT INTO dbo.CustomerCreditPolicies (CustomerID, CreditEnabled, CreditLimit, PaymentTermDays, CreditStatus, CreatedAt, UpdatedAt)
             VALUES ('{customer}', 1, 1000, 30, N'Active', SYSUTCDATETIME(), SYSUTCDATETIME());
             """);
        var sale = Guid.NewGuid();
        await central.AsFollowerAsync(async () =>
        {
            var three = await SaveAsync(shop, "الثلاثة بعشرة", 10m, (3m, [Water]));
            var coordinator = new CreditSaleCoordinator(new CreditReservationService(), new CreditSaleDocumentWriter(shop.Checkout));
            var session = (Guid)(await central.ScalarAsync("SELECT CashSessionID FROM dbo.POSCashSessions;"))!;
            CreditSaleRequest Request(Guid id, decimal discount) => new(
                Guid.NewGuid(), id, Guid.NewGuid(), FollowerCentralDatabase.Business, FollowerCentralDatabase.Branch, Actor.StationId, Actor.DeviceId,
                session, customer, Actor.UserId, Guid.Empty, 12m - discount, 0m, 12m - discount,
                [new CreditSaleLine(Water, 3m)], [new CheckoutOfferInput { OfferId = three, Count = 1, Discount = discount }]);
            await using var one = await central.OpenAsync();
            await using var two = await central.OpenAsync();
            var refused = await coordinator.StageAsync(one, two, Request(Guid.NewGuid(), 4m), true, false, false, null, None);
            Assert.NotEqual(CreditSaleOutcome.Completed, refused.Outcome);
            Assert.Equal(CheckoutOffers.ChangedMessage, refused.Message);
            var done = await coordinator.StageAsync(one, two, Request(sale, 2m), true, false, false, null, None);
            Assert.True(done.Outcome == CreditSaleOutcome.Completed, done.Outcome + " " + done.Message);
        });
        Assert.Equal(10m, Convert.ToDecimal(await central.ScalarAsync($"SELECT Total FROM dbo.Sales WHERE SaleID = '{sale}';")));
        Assert.Equal(1, await central.CountAsync($"SELECT COUNT(*) FROM dbo.SaleOffers WHERE SaleID = '{sale}' AND DiscountTotal = 2;"));

        // ترحيل بيعة فرع بقاعدة مستقلة إلى المركز، ونسخ العروض من المركز إلى الفرع.
        await using var target = await FollowerCentralDatabase.CreateAsync("OffersRelay");
        await using var branch = await central.OpenAsync();
        await using var remote = await target!.OpenAsync();
        Assert.Equal(1, await BundleOffersService.MirrorAsync(branch, remote, None));
        Assert.Equal(0, await BundleOffersService.MirrorAsync(branch, remote, None));
        await central.ExecuteAsync("UPDATE dbo.BundleOffers SET IsDeleted = 1, UpdatedAt = DATEADD(SECOND, 1, UpdatedAt);");
        Assert.Equal(1, await BundleOffersService.MirrorAsync(branch, remote, None));
        Assert.Equal(1, await target.CountAsync("SELECT COUNT(*) FROM dbo.BundleOffers WHERE IsDeleted = 1;"));

        await using (var transaction = (Microsoft.Data.SqlClient.SqlTransaction)await branch.BeginTransactionAsync())
        {
            await SaleCentralRelay.EnqueueCompletedAsync(branch, transaction, sale, None);
            await transaction.CommitAsync();
        }

        await target.ExecuteAsync("INSERT INTO dbo.Items (ItemID, ItemNumber, ItemName, IsActive, IsProhibited, IsPublishedOnline, CreatedAt, UpdatedAt) VALUES ('" + Water + "', N'7', N'ماء', 1, 0, 0, SYSUTCDATETIME(), SYSUTCDATETIME());");
        await SaleCentralRelay.RelayAsync(remote, branch, None);
        Assert.Equal(1, await target.CountAsync($"SELECT COUNT(*) FROM dbo.SaleOffers WHERE SaleID = '{sale}' AND OfferCount = 1 AND DiscountTotal = 2 AND CostTotal = 3;"));
    }

    [Fact]
    public async Task Definition_rules_on_central()
    {
        await using var shop = await ShopAsync("Setup");
        if (shop is null) return;
        await shop.Central.AsFollowerAsync(async () =>
        {
            // صنف الكيلو لا يُختار: البحث يعيد الوقية، والحفظ يرفضه.
            var found = Json(await shop.Offers.SearchItemsAsync(Actor, "1300", true, None)).GetProperty("items").EnumerateArray().Single();
            Assert.Equal("1360", found.GetProperty("itemNumber").GetString());
            Assert.True(found.GetProperty("weighed").GetBoolean());
            Assert.Equal(40m, found.GetProperty("price").GetDecimal());
            Assert.Equal(20m, found.GetProperty("cost").GetDecimal());
            Assert.Equal(JsonValueKind.Null, Json(await shop.Offers.SearchItemsAsync(Actor, "526", false, None)).GetProperty("items")[0].GetProperty("cost").ValueKind);
            await Assert.ThrowsAsync<InventoryException>(() => SaveAsync(shop, "كيلو", 100m, (1m, [Kilo])));

            var id = Guid.NewGuid();
            await shop.Offers.SaveAsync(Actor, new BundleOffersService.OfferRequest
            {
                OfferId = id, Name = "فرع آخر", Price = 10m, BranchIds = [FollowerCentralDatabase.OtherBranch],
                Components = [new() { Quantity = 3m, ItemIds = [Water] }],
            }, true, None);
            Assert.Equal(0, Json(await shop.Offers.CurrentAsync(Actor, None)).GetProperty("offers").GetArrayLength());
            var config = Json(await shop.Offers.SetStateAsync(Actor, id, null, true, true, None));
            Assert.Equal(0, config.GetProperty("offers").GetArrayLength());
            Assert.Equal(2, config.GetProperty("branches").GetArrayLength());
        });
    }
}
