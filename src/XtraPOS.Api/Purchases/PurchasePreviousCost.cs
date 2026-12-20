using System.Data;
using System.Text.Json;
using Microsoft.Data.SqlClient;
using XtraPOS.Api.Catalog;

namespace XtraPOS.Api.Purchases;

/// <summary>
/// «التكلفة قبل» و«آخر تكلفة» في فاتورة الشراء (المالك 20 ديسمبر 2026): آخر تكلفة شراء دخلت لهذا الصنف قبل الفاتورة،
/// سواء اشتُري بوحدته هذه أو بوحدته الخارجية أو الداخلية (تُحوَّل بعدد الوحدات). الصنف الذي لم يُشترَ قبلاً تُؤخذ تكلفته من جدول الأصناف.
/// </summary>
public static class PurchasePreviousCost
{
    public sealed record Previous(decimal Cost, string? Supplier, DateTime? Date, bool FromItemCard);

    public sealed record FamilyMember(Guid Item, Guid Owner, decimal Factor);

    /// <summary>كل الأصناف التي تشترك في مالك المخزون مع الأصناف المطلوبة (الحبة وكل علبها/كراتينها)، وعدد الحبات في كل منها.</summary>
    public static List<FamilyMember> Family(IEnumerable<Guid> itemIds, IReadOnlyList<StockUnitLink> links)
    {
        var owners = new HashSet<Guid>();
        foreach (var id in itemIds)
        {
            if (TryResolve(id, links) is { } resolution) owners.Add(resolution.StockOwnerItemId);
        }

        // من الحبة صعوداً إلى علبها وكراتينها، ثم يُتحقق من كل واحد بالحل الكامل (بدل حلّ كل أصناف الوحدات).
        var parents = links.ToLookup(link => link.InternalUnitItemId, link => link.ItemId);
        var candidates = new HashSet<Guid>(owners);
        var queue = new Queue<Guid>(owners);
        while (queue.Count > 0)
        {
            foreach (var parent in parents[queue.Dequeue()])
            {
                if (candidates.Add(parent)) queue.Enqueue(parent);
            }
        }

        var members = new List<FamilyMember>();
        foreach (var id in candidates)
        {
            if (TryResolve(id, links) is { } resolution && owners.Contains(resolution.StockOwnerItemId) && resolution.BaseQuantityFactor > 0)
            {
                members.Add(new FamilyMember(id, resolution.StockOwnerItemId, resolution.BaseQuantityFactor));
            }
        }

        return members;
    }

    /// <summary>تكلفة الحبة (وحدة المالك) بوحدة السطر.</summary>
    public static decimal InLineUnit(decimal ownerUnitCost, decimal lineFactor) => PurchaseRules.Round4(ownerUnitCost * lineFactor);

    /// <summary>
    /// لكل صنف: آخر تكلفة شراء مثبّتة قبل <paramref name="before"/> (بلا هذه الفاتورة) من <paramref name="purchases"/>،
    /// وإلا تكلفة بطاقة الصنف من <paramref name="cards"/>. الصنف بلا أي تكلفة لا يظهر في النتيجة.
    /// </summary>
    public static async Task<Dictionary<Guid, Previous>> ReadAsync(
        SqlConnection purchases,
        SqlTransaction? transaction,
        SqlConnection? cards,
        Guid businessId,
        Guid branchId,
        IReadOnlyList<StockUnitLink> links,
        IReadOnlyCollection<Guid> itemIds,
        Guid? excludeInvoice,
        DateTime? before,
        CancellationToken cancellationToken)
    {
        var result = new Dictionary<Guid, Previous>();
        if (itemIds.Count == 0) return result;
        var family = Family(itemIds, links);
        // صنف بسلسلة وحدات غير صالحة: يُبحث عنه وحده كما هو.
        foreach (var id in itemIds)
        {
            if (family.All(member => member.Item != id) && TryResolve(id, links) is null) family.Add(new FamilyMember(id, id, 1m));
        }

        var lastByOwner = new Dictionary<Guid, (decimal OwnerCost, string Supplier, DateTime Date)>();
        await using (var command = new SqlCommand(
            """
            SELECT Owner, OwnerCost, SupplierName, InvoiceDate FROM (
                SELECT family.owner AS Owner, line.UnitCost / family.factor AS OwnerCost, invoice.SupplierName, invoice.InvoiceDate,
                       ROW_NUMBER() OVER (PARTITION BY family.owner
                                          ORDER BY COALESCE(invoice.ApprovedAt, invoice.CreatedAt) DESC, invoice.InvoiceDate DESC, line.LineNumber DESC) AS Position
                FROM dbo.PurchaseInvoiceLines AS line
                INNER JOIN dbo.PurchaseInvoices AS invoice ON invoice.InvoiceID = line.InvoiceID
                INNER JOIN OPENJSON(@family) WITH (
                    item uniqueidentifier '$.item',
                    owner uniqueidentifier '$.owner',
                    factor decimal(19, 6) '$.factor') AS family ON family.item = line.ItemID
                WHERE invoice.Status = N'Approved' AND invoice.BusinessID = @business
                  AND line.Quantity > 0 AND line.UnitCost > 0
                  AND (@exclude IS NULL OR invoice.InvoiceID <> @exclude)
                  AND (@before IS NULL OR COALESCE(invoice.ApprovedAt, invoice.CreatedAt) < @before)) AS ranked
            WHERE Position = 1;
            """,
            purchases,
            transaction))
        {
            command.Parameters.Add("@family", SqlDbType.NVarChar, -1).Value =
                JsonSerializer.Serialize(family.Select(member => new { item = member.Item, owner = member.Owner, factor = member.Factor }));
            command.Parameters.Add("@business", SqlDbType.UniqueIdentifier).Value = businessId;
            command.Parameters.Add("@exclude", SqlDbType.UniqueIdentifier).Value = (object?)excludeInvoice ?? DBNull.Value;
            command.Parameters.Add("@before", SqlDbType.DateTime2).Value = (object?)before ?? DBNull.Value;
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                lastByOwner[reader.GetGuid(0)] = (reader.GetDecimal(1), reader.GetString(2), reader.GetDateTime(3));
            }
        }

        var missing = new List<(Guid Item, Guid Owner, decimal Factor)>();
        foreach (var id in itemIds)
        {
            var resolution = TryResolve(id, links);
            var owner = resolution?.StockOwnerItemId ?? id;
            var factor = resolution?.BaseQuantityFactor ?? 1m;
            if (lastByOwner.TryGetValue(owner, out var last))
            {
                result[id] = new Previous(InLineUnit(last.OwnerCost, factor), last.Supplier, last.Date, false);
            }
            else
            {
                missing.Add((id, owner, factor));
            }
        }

        if (missing.Count == 0) return result;
        var cardCosts = await CardCostsAsync(cards ?? purchases, cards is null ? transaction : null, branchId,
            missing.SelectMany(item => new[] { item.Item, item.Owner }).Distinct().ToList(), cancellationToken);
        foreach (var item in missing)
        {
            decimal? cost = cardCosts.TryGetValue(item.Item, out var own) ? own
                : cardCosts.TryGetValue(item.Owner, out var ownerCost) ? InLineUnit(ownerCost, item.Factor)
                : null;
            if (cost is decimal value) result[item.Item] = new Previous(value, null, null, true);
        }

        return result;
    }

    /// <summary>تكلفة بطاقة الصنف كما في «استعراض الأصناف» (ItemViewCost): هذا الفرع، ثم أي فرع، ثم آخر ItemCosts من المركز.</summary>
    private static async Task<Dictionary<Guid, decimal>> CardCostsAsync(
        SqlConnection connection,
        SqlTransaction? transaction,
        Guid branchId,
        IReadOnlyList<Guid> itemIds,
        CancellationToken cancellationToken)
    {
        var costs = new Dictionary<Guid, decimal>();
        await using var command = new SqlCommand(
            """
            SELECT ids.ItemID, COALESCE(
                (SELECT TOP (1) UnitCost FROM dbo.ItemBranchInventory WHERE BranchID = @branch AND ItemID = ids.ItemID AND UnitCost > 0),
                (SELECT TOP (1) UnitCost FROM dbo.BranchStockBalances WHERE BranchID = @branch AND ItemID = ids.ItemID AND UnitCost > 0),
                (SELECT TOP (1) UnitCost FROM dbo.ItemBranchInventory WHERE ItemID = ids.ItemID AND UnitCost > 0 ORDER BY UpdatedAt DESC),
                (SELECT TOP (1) UnitCost FROM dbo.BranchStockBalances WHERE ItemID = ids.ItemID AND UnitCost > 0 ORDER BY UpdatedAt DESC),
                (SELECT TOP (1) TRY_CONVERT(decimal(19, 4), JSON_VALUE(log.Payload, '$.unitCost'))
                 FROM dbo.SyncChangeLog AS log
                 WHERE log.EntityType = N'ItemCosts' AND log.EntityId = ids.ItemID AND ISJSON(log.Payload) = 1
                   AND TRY_CONVERT(decimal(19, 4), JSON_VALUE(log.Payload, '$.unitCost')) > 0
                 ORDER BY log.ChangeSequence DESC))
            FROM (SELECT DISTINCT TRY_CONVERT(uniqueidentifier, value) AS ItemID FROM STRING_SPLIT(@ids, N',')) AS ids
            WHERE ids.ItemID IS NOT NULL;
            """,
            connection,
            transaction);
        command.Parameters.Add("@branch", SqlDbType.UniqueIdentifier).Value = branchId;
        command.Parameters.Add("@ids", SqlDbType.NVarChar, -1).Value = string.Join(",", itemIds.Select(id => id.ToString("D")));
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            if (!reader.IsDBNull(1)) costs[reader.GetGuid(0)] = reader.GetDecimal(1);
        }

        return costs;
    }

    private static StockOwnerResolution? TryResolve(Guid itemId, IReadOnlyList<StockUnitLink> links)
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
}
