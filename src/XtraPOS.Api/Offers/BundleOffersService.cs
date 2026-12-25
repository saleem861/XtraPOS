using System.Data;
using Microsoft.Data.SqlClient;
using XtraPOS.Api.Catalog;
using XtraPOS.Api.Data;
using XtraPOS.Api.Inventory;
using XtraPOS.Api.Sales;
using XtraPOS.Api.Security;
using XtraPOS.Api.Sync;

namespace XtraPOS.Api.Offers;

/// <summary>
/// «العروض والحزم»: الضبط والتقرير على المركز (المدير والمشرف)، وعروض شاشة البيع من قاعدة الجهاز
/// (الفرع نسخة من المركز تُسحب كل دقيقة، فالعرض يعمل دون اتصال).
/// </summary>
public sealed class BundleOffersService(
    SqlConnectionFactory connections,
    SyncEndpointStore endpoints,
    InventoryCountService inventory,
    ILogger<BundleOffersService> logger)
{
    public const string CentralRequired = "العروض تُضبط على المركز، والمركز غير متاح الآن.";
    public const string MigrationMissing = "قاعدة المركز لم تُحدَّث بعد للعروض (الترحيل 096).";
    public const int MaxReportDays = 92;

    public sealed class OfferRequest
    {
        public Guid? OfferId { get; set; }
        public string? Name { get; set; }
        public decimal? Price { get; set; }
        public List<ComponentRequest>? Components { get; set; }
        public List<Guid>? BranchIds { get; set; }
        public int? MaxPerSale { get; set; }
        public DateOnly? StartDate { get; set; }
        public DateOnly? EndDate { get; set; }
        public bool IsActive { get; set; } = true;
    }

    public sealed class ComponentRequest
    {
        public decimal Quantity { get; set; }
        public List<Guid>? ItemIds { get; set; }
    }

    private sealed record ItemInfo(Guid ItemId, string ItemNumber, string? ItemName, decimal? Price, decimal? Cost, bool Weighed);

    private static DateOnly Today() => DateOnly.FromDateTime(
        TimeZoneInfo.ConvertTimeFromUtc(DateTime.UtcNow, Endpoints.SalesInquiryEndpoints.BusinessZone()));

    // ------------------------------------------------------------------ شاشة البيع

    /// <summary>عروض هذا الفرع العاملة الآن أو القادمة. الشاشة تصفّيها باليوم، فالمحفوظ دون اتصال يبقى صحيحاً.</summary>
    public async Task<object> CurrentAsync(PosDeviceContext actor, CancellationToken cancellationToken)
    {
        await using var local = new SqlConnection(connections.CreateBranchConnectionString());
        await local.OpenAsync(cancellationToken);
        if (!await BundleOfferStore.ReadyAsync(local, cancellationToken)) return new { now = DateTime.UtcNow, offers = Array.Empty<object>() };
        var branchName = await BundleOfferStore.BranchNameAsync(local, actor.BranchId, cancellationToken);
        var today = Today();
        var offers = (await BundleOfferStore.ReadAsync(local, actor.BusinessId, cancellationToken))
            .Select(row => row.Offer)
            .Where(offer => offer.IsActive && offer.EndDate >= today && BundleOfferRules.InBranch(offer, actor.BranchId, branchName))
            .Select(offer => new { offer.OfferId, offer.Name, offer.Price, offer.Components, offer.MaxPerSale, offer.StartDate, offer.EndDate });
        return new { now = DateTime.UtcNow, offers };
    }

    /// <summary>قاعدة الفرع: نسخة من عروض المركز، ومعها ما أُوقف أو حُذف.</summary>
    public async Task<int> PullAsync(CancellationToken cancellationToken)
    {
        var branchConnection = connections.TryCreateBranchConnectionString();
        if (branchConnection is null || await endpoints.ReadSettingsAsync(DatabaseRole.Central, cancellationToken) is null) return 0;
        await using var local = new SqlConnection(branchConnection);
        await local.OpenAsync(cancellationToken);
        if (!await BundleOfferStore.ReadyAsync(local, cancellationToken)) return 0;
        await using var central = await inventory.OpenCentralAsync(cancellationToken);
        if (central is null || !await BundleOfferStore.ReadyAsync(central, cancellationToken)) return 0;
        return await MirrorAsync(central, local, cancellationToken);
    }

    public static async Task<int> MirrorAsync(SqlConnection central, SqlConnection local, CancellationToken cancellationToken)
    {
        var known = (await BundleOfferStore.ReadAsync(local, null, cancellationToken, withDeleted: true)).ToDictionary(row => row.Offer.OfferId, row => row.UpdatedAt);
        DateTime? since = known.Count == 0 ? null : known.Values.Max().AddMinutes(-10);
        var copied = 0;
        foreach (var row in await BundleOfferStore.ReadAsync(central, null, cancellationToken, since: since, withDeleted: true))
        {
            if (known.TryGetValue(row.Offer.OfferId, out var updated) && updated == row.UpdatedAt) continue;
            await BundleOfferStore.SaveAsync(local, row, cancellationToken);
            copied++;
        }

        return copied;
    }

    // ------------------------------------------------------------------ الضبط

    public async Task<object> ConfigAsync(PosDeviceContext actor, bool seeProfit, CancellationToken cancellationToken)
    {
        await using var central = await RequireCentralAsync(cancellationToken);
        var rows = await BundleOfferStore.ReadAsync(central, actor.BusinessId, cancellationToken);
        var info = await DescribeAsync(
            central, actor.BranchId, rows.SelectMany(row => row.Offer.Components).SelectMany(component => component.Items).Select(item => item.ItemId ?? Guid.Empty), seeProfit, cancellationToken);
        return new
        {
            today = Today(),
            seeProfit,
            branches = await BranchesAsync(central, actor.BusinessId, cancellationToken),
            offers = rows.Select(row => new
            {
                row.Offer.OfferId,
                row.Offer.Name,
                row.Offer.Price,
                row.Offer.MaxPerSale,
                row.Offer.StartDate,
                row.Offer.EndDate,
                row.Offer.IsActive,
                branches = row.Offer.Branches ?? [],
                components = row.Offer.Components.Select(component => new
                {
                    component.Quantity,
                    items = component.Items.Select(item => info.TryGetValue(item.ItemId ?? Guid.Empty, out var found)
                        ? found
                        : new ItemInfo(item.ItemId ?? Guid.Empty, item.ItemNumber, item.ItemName, null, null, false)),
                }),
                createdByName = row.CreatedByName,
                updatedByName = row.UpdatedByName,
                updatedAt = DateTime.SpecifyKind(row.UpdatedAt, DateTimeKind.Utc),
            }),
        };
    }

    public async Task<object> SaveAsync(PosDeviceContext actor, OfferRequest request, bool seeProfit, CancellationToken cancellationToken)
    {
        await using (var central = await RequireCentralAsync(cancellationToken))
        {
            var start = request.StartDate ?? Today();
            var end = request.EndDate ?? start.AddDays(14);
            var wanted = (request.Components ?? []).SelectMany(component => component.ItemIds ?? []).Distinct().ToList();
            if (wanted.Count > BundleOfferRules.MaxComponents * BundleOfferRules.MaxItemsPerComponent) throw new InventoryException("أصناف العرض أكثر من المسموح.");
            var info = await DescribeAsync(central, actor.BranchId, wanted, false, cancellationToken);
            var missing = wanted.FirstOrDefault(id => !info.ContainsKey(id));
            if (missing != Guid.Empty || wanted.Contains(Guid.Empty)) throw new InventoryException("صنف في العرض غير موجود.");
            var kilo = await KiloOwnerAsync(central, cancellationToken);
            if (kilo is { } owner && info.Values.Any(item => item.ItemNumber == VariableValuePricing.ReferenceItemNumber))
            {
                throw new InventoryException($"معسل الميزان يدخل العرض بالصنف {owner.Number}، لا بصنف الكيلو {VariableValuePricing.ReferenceItemNumber}.");
            }

            var components = (request.Components ?? []).Select(component => new OfferComponent(
                component.Quantity,
                (component.ItemIds ?? []).Select(id => info[id]).Select(item => new OfferItem(item.ItemId, item.ItemNumber, item.ItemName)).ToList())).ToList();
            var error = BundleOfferRules.Validate(request.Name, request.Price, components, request.MaxPerSale, start, end);
            if (error is not null) throw new InventoryException(error);

            List<OfferBranch>? branches = null;
            if (request.BranchIds is { Count: > 0 })
            {
                var all = await BranchesAsync(central, actor.BusinessId, cancellationToken);
                branches = all.Where(branch => request.BranchIds.Contains(branch.BranchId)).ToList();
                if (branches.Count == 0) throw new InventoryException("اختر فرعاً موجوداً، أو كل الفروع.");
            }

            var existing = await BundleOfferStore.ReadAsync(central, actor.BusinessId, cancellationToken);
            var id = request.OfferId is Guid known && known != Guid.Empty ? known : Guid.NewGuid();
            var before = existing.FirstOrDefault(row => row.Offer.OfferId == id);
            if (before is null && existing.Count >= BundleOfferRules.MaxOffers) throw new InventoryException($"أقصى عدد للعروض {BundleOfferRules.MaxOffers}. احذف عرضاً قديماً.");
            var now = await ClockAsync(central, cancellationToken);
            await BundleOfferStore.SaveAsync(
                central,
                new BundleOfferStore.Row(
                    new BundleOffer(id, request.Name!.Trim(), decimal.Round(request.Price!.Value, 2, MidpointRounding.AwayFromZero), components, branches, request.MaxPerSale, start, end, request.IsActive),
                    actor.BusinessId, false, before?.CreatedAt ?? now, before?.CreatedByName ?? actor.DisplayName, now, actor.DisplayName),
                cancellationToken);
            logger.LogInformation("Bundle offer {Offer} saved by {User}.", id, actor.UserId);
        }

        return await ConfigAsync(actor, seeProfit, cancellationToken);
    }

    /// <summary>إيقاف أو تشغيل، أو حذف. المحذوف يبقى في القاعدة: تقرير ما بيع به يعتمد على SaleOffers.</summary>
    public async Task<object> SetStateAsync(PosDeviceContext actor, Guid offerId, bool? active, bool delete, bool seeProfit, CancellationToken cancellationToken)
    {
        await using (var central = await RequireCentralAsync(cancellationToken))
        {
            var row = (await BundleOfferStore.ReadAsync(central, actor.BusinessId, cancellationToken)).FirstOrDefault(entry => entry.Offer.OfferId == offerId)
                ?? throw new InventoryException("العرض غير موجود.", StatusCodes.Status404NotFound);
            await BundleOfferStore.SaveAsync(
                central,
                row with
                {
                    Offer = row.Offer with { IsActive = !delete && (active ?? row.Offer.IsActive) },
                    IsDeleted = delete,
                    UpdatedAt = await ClockAsync(central, cancellationToken),
                    UpdatedByName = actor.DisplayName,
                },
                cancellationToken);
            logger.LogInformation("Bundle offer {Offer} state changed (active {Active}, deleted {Deleted}) by {User}.", offerId, active, delete, actor.UserId);
        }

        return await ConfigAsync(actor, seeProfit, cancellationToken);
    }

    public async Task<object> SearchItemsAsync(PosDeviceContext actor, string? query, bool seeProfit, CancellationToken cancellationToken)
    {
        var text = (query ?? "").Trim();
        if (text.Length == 0) return new { items = Array.Empty<object>() };
        await using var central = await RequireCentralAsync(cancellationToken);
        var kilo = await KiloOwnerAsync(central, cancellationToken);
        if (kilo is { } owner && text == VariableValuePricing.ReferenceItemNumber) text = owner.Number;
        var ids = new List<Guid>();
        await using (var command = new SqlCommand(
            """
            SELECT TOP (25) ItemID FROM dbo.Items
            WHERE IsActive = 1 AND (@kilo IS NULL OR ItemNumber <> @kilo)
              AND (ItemNumber = @text OR ItemNumber LIKE @prefix OR ItemName LIKE @contains)
            ORDER BY CASE WHEN ItemNumber = @text THEN 0 WHEN ItemNumber LIKE @prefix THEN 1 ELSE 2 END, ItemNumber;
            """,
            central))
        {
            var escaped = text.Replace("[", "[[]").Replace("%", "[%]").Replace("_", "[_]");
            command.Parameters.Add("@kilo", SqlDbType.NVarChar, 100).Value = kilo is null ? DBNull.Value : VariableValuePricing.ReferenceItemNumber;
            command.Parameters.Add("@text", SqlDbType.NVarChar, 100).Value = text;
            command.Parameters.Add("@prefix", SqlDbType.NVarChar, 210).Value = escaped + "%";
            command.Parameters.Add("@contains", SqlDbType.NVarChar, 520).Value = "%" + escaped.Replace(' ', '%') + "%";
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken)) ids.Add(reader.GetGuid(0));
        }

        var info = await DescribeAsync(central, actor.BranchId, ids, seeProfit, cancellationToken);
        return new { items = ids.Where(info.ContainsKey).Select(id => info[id]) };
    }

    // ------------------------------------------------------------------ التقرير

    /// <summary>
    /// أداء كل عرض في الفترة: ما بيع منه ومبيعاته وخصمه وربحه، لكل بائع وفرع، و«الفرص»: الفواتير التي فيها صنف من أصنافه
    /// أثناء العرض. نسبة التحويل = فواتير العرض ÷ الفرص.
    /// </summary>
    public async Task<object> ReportAsync(PosDeviceContext actor, DateOnly? from, DateOnly? to, bool seeProfit, CancellationToken cancellationToken)
    {
        var today = Today();
        var end = to ?? today;
        var start = from ?? end.AddDays(-13);
        if (end < start) (start, end) = (end, start);
        if (end.DayNumber - start.DayNumber >= MaxReportDays) start = end.AddDays(-(MaxReportDays - 1));
        await using var central = await RequireCentralAsync(cancellationToken);
        var known = (await BundleOfferStore.ReadAsync(central, actor.BusinessId, cancellationToken, withDeleted: true)).ToDictionary(row => row.Offer.OfferId);
        var sold = new List<SoldRow>();
        await using (var command = new SqlCommand(
            """
            SELECT entry.OfferID, MAX(entry.OfferName), branch.BranchName, sale.CashierUserID, MAX(cashier.DisplayName),
                   SUM(entry.OfferCount), COUNT(DISTINCT CASE WHEN entry.OfferCount > 0 THEN entry.SaleID END),
                   SUM(entry.RegularTotal - entry.DiscountTotal), SUM(entry.DiscountTotal),
                   SUM(entry.RegularTotal - entry.DiscountTotal - entry.CostTotal),
                   SUM(CASE WHEN entry.CostTotal IS NULL THEN 1 ELSE 0 END)
            FROM dbo.SaleOffers AS entry
            INNER JOIN dbo.Sales AS sale ON sale.SaleID = entry.SaleID
            INNER JOIN dbo.Branches AS branch ON branch.BranchID = sale.BranchID
            LEFT JOIN dbo.Users AS cashier ON cashier.UserID = sale.CashierUserID
            WHERE sale.BusinessID = @business AND sale.Status = N'Completed' AND sale.CompletedAt >= @from AND sale.CompletedAt < @to
            GROUP BY entry.OfferID, branch.BranchName, sale.CashierUserID;
            """,
            central) { CommandTimeout = 60 })
        {
            Period(command, actor.BusinessId, start, end);
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                sold.Add(new SoldRow(
                    reader.GetGuid(0), reader.GetString(1), reader.GetString(2).Trim(), reader.GetGuid(3), reader.IsDBNull(4) ? null : reader.GetString(4),
                    reader.GetInt32(5), reader.GetInt32(6), reader.GetDecimal(7), reader.GetDecimal(8),
                    reader.IsDBNull(9) || reader.GetInt32(10) > 0 ? null : reader.GetDecimal(9)));
            }
        }

        var offers = new List<object>();
        var ids = sold.Select(row => row.OfferId)
            .Concat(known.Values.Where(row => !row.IsDeleted && row.Offer.StartDate <= end && row.Offer.EndDate >= start).Select(row => row.Offer.OfferId))
            .Distinct();
        foreach (var id in ids)
        {
            var rows = sold.Where(row => row.OfferId == id).ToList();
            var offer = known.TryGetValue(id, out var definition) ? definition.Offer : null;
            var chances = offer is null ? null : await ChancesAsync(central, actor.BusinessId, offer, start, end, cancellationToken);
            object Line(string? name, List<SoldRow> group, int? total) => new
            {
                name,
                count = group.Sum(row => row.Count),
                invoices = group.Sum(row => row.Invoices),
                sales = group.Sum(row => row.Sales),
                discount = group.Sum(row => row.Discount),
                profit = seeProfit && group.All(row => row.Profit is not null) ? group.Sum(row => row.Profit) : null,
                chances = total,
                rate = total is > 0 ? Math.Round(Math.Min(100m, group.Sum(row => row.Invoices) * 100m / total.Value), 1) : (decimal?)null,
            };
            offers.Add(new
            {
                offerId = id,
                startDate = offer?.StartDate,
                endDate = offer?.EndDate,
                price = offer?.Price,
                isActive = offer?.IsActive == true && definition?.IsDeleted == false,
                total = Line(offer?.Name ?? rows.FirstOrDefault()?.OfferName, rows, chances?.Values.Sum()),
                sellers = Keys(rows.Select(row => row.UserId), chances?.Keys.Select(key => key.UserId)).Select(user => Line(
                        rows.FirstOrDefault(row => row.UserId == user)?.UserName ?? chances?.Keys.FirstOrDefault(key => key.UserId == user)?.UserName,
                        rows.Where(row => row.UserId == user).ToList(),
                        chances?.Where(pair => pair.Key.UserId == user).Sum(pair => pair.Value))),
                branches = Keys(rows.Select(row => row.Branch), chances?.Keys.Select(key => key.Branch)).Select(branch => Line(
                        branch,
                        rows.Where(row => row.Branch == branch).ToList(),
                        chances?.Where(pair => pair.Key.Branch == branch).Sum(pair => pair.Value))),
            });
        }

        return new { from = start, to = end, seeProfit, offers };
    }

    private static IEnumerable<T> Keys<T>(IEnumerable<T> first, IEnumerable<T>? second) => first.Concat(second ?? []).Distinct();

    private sealed record SoldRow(Guid OfferId, string OfferName, string Branch, Guid UserId, string? UserName, int Count, int Invoices, decimal Sales, decimal Discount, decimal? Profit);

    private sealed record ChanceKey(string Branch, Guid UserId, string? UserName);

    private static async Task<Dictionary<ChanceKey, int>> ChancesAsync(
        SqlConnection central, Guid businessId, BundleOffer offer, DateOnly from, DateOnly to, CancellationToken cancellationToken)
    {
        var result = new Dictionary<ChanceKey, int>();
        var start = offer.StartDate > from ? offer.StartDate : from;
        var end = offer.EndDate < to ? offer.EndDate : to;
        var numbers = offer.Components.SelectMany(component => component.Items).Select(item => item.ItemNumber.Trim()).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        if (end < start || numbers.Count == 0) return result;
        var list = string.Join(", ", numbers.Select((_, index) => $"@n{index}"));
        await using var command = new SqlCommand(
            $"""
             SELECT sale.BranchID, branch.BranchName, sale.CashierUserID, MAX(cashier.DisplayName), COUNT(*)
             FROM dbo.Sales AS sale
             INNER JOIN dbo.Branches AS branch ON branch.BranchID = sale.BranchID
             LEFT JOIN dbo.Users AS cashier ON cashier.UserID = sale.CashierUserID
             WHERE sale.BusinessID = @business AND sale.Status = N'Completed' AND sale.CompletedAt >= @from AND sale.CompletedAt < @to
               AND EXISTS (SELECT 1 FROM dbo.SaleItems AS line WHERE line.SaleID = sale.SaleID AND line.Quantity > 0
                           AND (line.ItemNumberSnapshot IN ({list})
                                OR (line.PricingMode = N'{VariableValuePricing.Mode}' AND line.StockOwnerItemNumberSnapshot IN ({list}))))
             GROUP BY sale.BranchID, branch.BranchName, sale.CashierUserID;
             """,
            central) { CommandTimeout = 60 };
        Period(command, businessId, start, end);
        for (var index = 0; index < numbers.Count; index++) command.Parameters.Add($"@n{index}", SqlDbType.NVarChar, 100).Value = numbers[index];
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            var branch = reader.GetString(1).Trim();
            if (!BundleOfferRules.InBranch(offer, reader.GetGuid(0), branch)) continue;
            var key = new ChanceKey(branch, reader.GetGuid(2), reader.IsDBNull(3) ? null : reader.GetString(3));
            result[key] = result.GetValueOrDefault(key) + reader.GetInt32(4);
        }

        return result;
    }

    private static void Period(SqlCommand command, Guid businessId, DateOnly from, DateOnly to)
    {
        var zone = Endpoints.SalesInquiryEndpoints.BusinessZone();
        DateTime Utc(DateOnly day) => TimeZoneInfo.ConvertTimeToUtc(DateTime.SpecifyKind(day.ToDateTime(TimeOnly.MinValue), DateTimeKind.Unspecified), zone);
        command.Parameters.Add("@business", SqlDbType.UniqueIdentifier).Value = businessId;
        command.Parameters.Add("@from", SqlDbType.DateTime2).Value = Utc(from);
        command.Parameters.Add("@to", SqlDbType.DateTime2).Value = Utc(to.AddDays(1));
    }

    // ------------------------------------------------------------------ مساعدات

    private static async Task<DateTime> ClockAsync(SqlConnection central, CancellationToken cancellationToken)
    {
        await using var command = new SqlCommand("SELECT CAST(SYSUTCDATETIME() AS datetime2(3));", central);
        return (DateTime)(await command.ExecuteScalarAsync(cancellationToken))!;
    }

    /// <summary>فروع المركز بالاسم، والنقاط التابعة (بنفس الاسم) فرع واحد.</summary>
    private static async Task<List<OfferBranch>> BranchesAsync(SqlConnection central, Guid businessId, CancellationToken cancellationToken)
    {
        var list = new List<OfferBranch>();
        await using var command = new SqlCommand(
            "SELECT BranchID, BranchName FROM dbo.Branches WHERE BusinessID = @business AND IsActive = 1 ORDER BY CreatedAt, BranchID;", central);
        command.Parameters.Add("@business", SqlDbType.UniqueIdentifier).Value = businessId;
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken)) list.Add(new OfferBranch(reader.GetGuid(0), reader.GetString(1).Trim()));
        return list.GroupBy(branch => branch.BranchName).Select(group => group.First()).OrderBy(branch => branch.BranchName).ToList();
    }

    private static async Task<List<StockUnitLink>> LinksAsync(SqlConnection connection, CancellationToken cancellationToken)
    {
        var links = new List<StockUnitLink>();
        await using var command = new SqlCommand(
            "SELECT ItemID, InternalUnitItemID, UnitsPerPackage FROM dbo.ItemUnits WHERE IsActive = 1 AND InternalUnitItemID IS NOT NULL AND UnitsPerPackage > 0;", connection);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken)) links.Add(new StockUnitLink(reader.GetGuid(0), reader.GetGuid(1), reader.GetDecimal(2)));
        return links;
    }

    /// <summary>مالك مخزون صنف الميزان (الوقية 1360 للكيلو 1300)، أو null إن لم يكن مربوطاً بوحدة أصغر.</summary>
    private static async Task<(Guid ItemId, string Number)?> KiloOwnerAsync(SqlConnection central, CancellationToken cancellationToken)
    {
        await using var read = new SqlCommand("SELECT ItemID FROM dbo.Items WHERE ItemNumber = @number;", central);
        read.Parameters.Add("@number", SqlDbType.NVarChar, 100).Value = VariableValuePricing.ReferenceItemNumber;
        if (await read.ExecuteScalarAsync(cancellationToken) is not Guid kilo) return null;
        var owner = TryOwner(kilo, await LinksAsync(central, cancellationToken));
        if (owner is null || owner.OwnsPhysicalStock) return null;
        await using var name = new SqlCommand("SELECT ItemNumber FROM dbo.Items WHERE ItemID = @id;", central);
        name.Parameters.Add("@id", SqlDbType.UniqueIdentifier).Value = owner.StockOwnerItemId;
        return await name.ExecuteScalarAsync(cancellationToken) is string number ? (owner.StockOwnerItemId, number) : null;
    }

    private static StockOwnerResolution? TryOwner(Guid itemId, List<StockUnitLink> links)
    {
        try
        {
            return StockOwnership.Resolve(itemId, links);
        }
        catch (StockOwnershipException)
        {
            return null;
        }
    }

    private static async Task<Dictionary<Guid, ItemInfo>> DescribeAsync(
        SqlConnection central, Guid branchId, IEnumerable<Guid> itemIds, bool withCost, CancellationToken cancellationToken)
    {
        var ids = itemIds.Where(id => id != Guid.Empty).Distinct().ToList();
        var result = new Dictionary<Guid, ItemInfo>();
        if (ids.Count == 0) return result;
        var kilo = await KiloOwnerAsync(central, cancellationToken);
        foreach (var chunk in ids.Chunk(500))
        {
            await using var command = new SqlCommand(
                $"""
                 SELECT item.ItemID, item.ItemNumber, item.ItemName, price.Price
                 FROM dbo.Items AS item
                 OUTER APPLY (
                     SELECT TOP (1) entry.Price FROM dbo.ItemPrices AS entry
                     INNER JOIN dbo.PriceTypes AS kind ON kind.PriceTypeID = entry.PriceTypeID
                     WHERE entry.ItemID = item.ItemID AND kind.PriceCode = @code AND kind.IsActive = 1 AND entry.IsActive = 1
                       AND (entry.BranchID = @branch OR entry.BranchID IS NULL)
                     ORDER BY CASE WHEN entry.BranchID = @branch THEN 0 ELSE 1 END
                 ) AS price
                 WHERE item.ItemID IN ({string.Join(", ", chunk.Select((_, index) => $"@i{index}"))});
                 """,
                central);
            command.Parameters.Add("@code", SqlDbType.NVarChar, 50).Value = PricingResolver.DefaultPriceCode;
            command.Parameters.Add("@branch", SqlDbType.UniqueIdentifier).Value = branchId;
            for (var index = 0; index < chunk.Length; index++) command.Parameters.Add($"@i{index}", SqlDbType.UniqueIdentifier).Value = chunk[index];
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                var id = reader.GetGuid(0);
                result[id] = new ItemInfo(
                    id, reader.GetString(1), reader.IsDBNull(2) ? null : reader.GetString(2), reader.IsDBNull(3) ? null : reader.GetDecimal(3), null,
                    kilo is null ? reader.GetString(1) == VariableValuePricing.ReferenceItemNumber : id == kilo.Value.ItemId);
            }
        }

        if (!withCost) return result;
        var links = await LinksAsync(central, cancellationToken);
        foreach (var id in result.Keys.ToList())
        {
            if (TryOwner(id, links) is not { } owner) continue;
            var cost = await ItemUnitCost.ReadAsync(central, branchId, id, owner.StockOwnerItemId, owner.BaseQuantityFactor, cancellationToken);
            if (cost.UnitCost is decimal unit) result[id] = result[id] with { Cost = decimal.Round(unit * owner.BaseQuantityFactor, 4, MidpointRounding.AwayFromZero) };
        }

        return result;
    }

    private async Task<SqlConnection> RequireCentralAsync(CancellationToken cancellationToken)
    {
        var central = await inventory.OpenCentralAsync(cancellationToken)
            ?? throw new InventoryException(CentralRequired, StatusCodes.Status503ServiceUnavailable);
        if (await BundleOfferStore.ReadyAsync(central, cancellationToken)) return central;
        await central.DisposeAsync();
        throw new InventoryException(MigrationMissing, StatusCodes.Status503ServiceUnavailable);
    }
}
