using System.Data;
using Microsoft.Data.SqlClient;
using XtraPOS.Api.Security;
using XtraPOS.Api.Sync;

namespace XtraPOS.Api.Catalog;

// «تفاصيل الصنف» بنفس نموذج «إضافة صنف»: قراءة الصنف كاملاً وحفظه في معاملة واحدة على القاعدة الهدف
// (المركز عند الربط)، وكل تغيير يُسجَّل في SyncChangeLog كما في الإنشاء.

public sealed record ItemFullPrice(string PriceCode, string PriceName, decimal? Price);

public sealed record ItemFullView(
    Guid ItemId,
    string ItemNumber,
    string ItemName,
    bool NameIsManual,
    string? ItemType,
    string? Manufacturer,
    string? Taste,
    string? Color,
    string? Size,
    string? Packing,
    string? Classification,
    string? CountryOfOrigin,
    string? DefaultSupplier,
    bool IsActive,
    bool IsProhibited,
    bool IsPublishedOnline,
    string RowVersion,
    IReadOnlyList<ItemFullPrice> Prices,
    decimal UnitsPerPackage,
    string? InternalUnitItemNumber,
    string? InternalUnitItemName,
    bool CostVisible,
    decimal? UnitCost,
    bool InventoryImportant,
    int? InventoryPage,
    bool CanEdit,
    bool ReadOnly,
    string? ReadOnlyMessage);

public sealed class UpdateItemFullRequest
{
    public string? RowVersion { get; set; }
    public string? ItemName { get; set; }
    public bool NameIsManual { get; set; }
    public string? ItemType { get; set; }
    public string? Manufacturer { get; set; }
    public string? Taste { get; set; }
    public string? Color { get; set; }
    public string? Size { get; set; }
    public string? Packing { get; set; }
    public string? Classification { get; set; }
    public string? CountryOfOrigin { get; set; }
    public string? DefaultSupplier { get; set; }
    public decimal UnitsPerPackage { get; set; } = 1m;
    public string? InternalUnitItemNumber { get; set; }
    public bool IsActive { get; set; } = true;
    public bool IsProhibited { get; set; }
    public bool IsPublishedOnline { get; set; }
    public decimal? UnitCost { get; set; }
    public List<CreateItemPrice> Prices { get; set; } = [];
    public bool InventoryImportant { get; set; }
    public int? InventoryPage { get; set; }
}

public sealed record ItemUpdateResult(string RowVersion, IReadOnlyList<ItemCatalogChange> Changes);

public sealed record ItemFullSaveResponse(string RowVersion);

public static class ItemFullRules
{
    /// <summary>قيمة الخاصية: من القائمة النشطة، أو القيمة المخزنة نفسها دون تغيير (قيم قديمة أُوقفت في القائمة).</summary>
    public static string? Resolve(ItemAttributeKindView? kind, string? raw, string? stored, int maxLength)
    {
        var value = ItemCreateRules.CleanAttribute(raw, maxLength);
        if (kind is null)
        {
            return value;
        }

        if (value is null)
        {
            if (kind.IsRequired)
            {
                throw new ItemEditException(StatusCodes.Status400BadRequest, $"اختر {kind.DisplayName}.");
            }

            return null;
        }

        var listed = ItemCreateRules.Match(kind.Values, value);
        if (listed is not null)
        {
            return listed.Value;
        }

        if (stored is not null
            && string.Equals(ArabicSearchNormalizer.NormalizeStrict(stored), ArabicSearchNormalizer.NormalizeStrict(value), StringComparison.Ordinal))
        {
            return stored;
        }

        throw new ItemEditException(StatusCodes.Status400BadRequest, $"«{value}» غير موجودة في قائمة {kind.DisplayName}. أضفها بزر «+» أولاً.");
    }

    /// <summary>الوحدة الداخلية «صنف آخر» فقط إن اختلف رقمها عن رقم الصنف؛ وإلا فالصنف وحدة نفسه.</summary>
    public static string? OtherUnitNumber(string itemNumber, string? internalUnitNumber)
    {
        var number = ArabicSearchNormalizer.NormalizeDigits(internalUnitNumber ?? "").Trim();
        return number.Length == 0 || string.Equals(number, itemNumber, StringComparison.Ordinal) ? null : number;
    }
}

public static partial class ItemCatalogStore
{
    private sealed record StoredFull(
        string ItemNumber,
        string? ItemType,
        string? Manufacturer,
        string? Taste,
        string? Color,
        string? Size,
        string? Packing,
        string? Classification,
        string? CountryOfOrigin,
        string? DefaultSupplier);

    private sealed record StoredUnit(Guid ItemUnitId, decimal UnitsPerPackage, Guid? InternalUnitItemId, string? InternalUnitItemNumber, string? InternalUnitItemName = null);

    public static async Task<ItemFullView?> ReadFullAsync(
        SqlConnection connection,
        Guid itemId,
        Guid branchId,
        bool costVisible,
        bool canEdit,
        CancellationToken cancellationToken)
    {
        ItemFullView? view = null;
        await using (var command = new SqlCommand(
            """
            SELECT ItemID, ItemNumber, ItemName, NameIsManual, ItemType, Manufacturer, Taste, Color, Size, Packing,
                   Classification, CountryOfOrigin, DefaultSupplier, IsActive, IsProhibited, IsPublishedOnline, RowVersion
            FROM dbo.Items
            WHERE ItemID = @item;
            """,
            connection))
        {
            command.Parameters.AddWithValue("@item", itemId);
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            if (!await reader.ReadAsync(cancellationToken))
            {
                return null;
            }

            string? Text(int index) => reader.IsDBNull(index) ? null : reader.GetString(index);
            view = new ItemFullView(
                reader.GetGuid(0),
                reader.GetString(1),
                reader.GetString(2),
                reader.GetBoolean(3),
                Text(4), Text(5), Text(6), Text(7), Text(8), Text(9), Text(10), Text(11), Text(12),
                reader.GetBoolean(13),
                reader.GetBoolean(14),
                reader.GetBoolean(15),
                RowVersions.Format((byte[])reader.GetValue(16)),
                [],
                1m,
                null,
                null,
                costVisible,
                null,
                false,
                null,
                canEdit,
                false,
                null);
        }

        var prices = new List<ItemFullPrice>();
        await using (var command = new SqlCommand(
            """
            SELECT type.PriceCode, type.PriceName, price.Price
            FROM dbo.PriceTypes AS type
            LEFT JOIN dbo.ItemPrices AS price
                ON price.PriceTypeID = type.PriceTypeID AND price.ItemID = @item AND price.BranchID IS NULL AND price.IsActive = 1
            WHERE type.IsActive = 1
            ORDER BY type.SortOrder, type.PriceCode;
            """,
            connection))
        {
            command.Parameters.AddWithValue("@item", itemId);
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                prices.Add(new ItemFullPrice(reader.GetString(0), reader.GetString(1), reader.IsDBNull(2) ? null : reader.GetDecimal(2)));
            }
        }

        var unit = await ReadOtherUnitAsync(connection, null, itemId, cancellationToken);
        // التكلفة من مصادر الاستعراض نفسها (ItemViewCost): على المركز ItemBranchInventory فارغ، فتُقرأ آخر ItemCosts.
        var cost = costVisible ? await ItemViewCost.ReadAsync(connection, branchId, itemId, cancellationToken) : null;

        var (important, page) = await ReadInventoryClassAsync(connection, null, view.ItemNumber, cancellationToken);
        return view with
        {
            Prices = prices,
            UnitsPerPackage = unit?.UnitsPerPackage ?? 1m,
            InternalUnitItemNumber = unit?.InternalUnitItemNumber ?? view.ItemNumber,
            InternalUnitItemName = unit?.InternalUnitItemName ?? view.ItemName,
            UnitCost = cost,
            InventoryImportant = important,
            InventoryPage = page,
        };
    }

    public static async Task<ItemUpdateResult> UpdateFullAsync(
        SqlConnection connection,
        CentralCaller caller,
        string? callerName,
        Guid itemId,
        UpdateItemFullRequest request,
        bool costAllowed,
        CancellationToken cancellationToken)
    {
        var name = ItemCreateRules.CleanName(request.ItemName);
        var prices = ItemCreateRules.CleanPrices(request.Prices);
        var (important, page) = ItemCreateRules.CleanInventoryClass(request.InventoryImportant, request.InventoryPage);
        ItemCreateRules.CheckUnits(request.UnitsPerPackage, request.UnitCost);
        var version = RowVersions.Parse(request.RowVersion);

        // التكلفة كما ظهرت في البطاقة، قبل أي كتابة.
        var shownCost = costAllowed && request.UnitCost is not null
            ? await ItemViewCost.ReadAsync(connection, caller.BranchId, itemId, cancellationToken)
            : null;

        await using var transaction = (SqlTransaction)await connection.BeginTransactionAsync(IsolationLevel.Serializable, cancellationToken);
        await AuthorizeAsync(connection, transaction, caller, [PermissionCodes.ItemsEditMaster], cancellationToken);
        var stored = await ReadStoredAsync(connection, transaction, itemId, cancellationToken)
            ?? throw new ItemEditException(StatusCodes.Status404NotFound, "الصنف غير موجود.");

        var kinds = await ReadKindsForAsync(connection, transaction,
        [
            ("Type", request.ItemType),
            ("Manufacturer", request.Manufacturer),
            ("Taste", request.Taste),
            ("Color", request.Color),
            ("Size", request.Size),
            ("Packing", request.Packing),
            ("Category", request.Classification),
            ("CountryOfOrigin", request.CountryOfOrigin),
            ("Supplier", request.DefaultSupplier),
        ], cancellationToken);
        ItemAttributeKindView? Kind(string code) => kinds.FirstOrDefault(kind => kind.KindCode == code);
        var itemType = ItemFullRules.Resolve(Kind("Type"), request.ItemType, stored.ItemType, ItemCreateRules.MaxAttributeLength);
        var manufacturer = ItemFullRules.Resolve(Kind("Manufacturer"), request.Manufacturer, stored.Manufacturer, ItemCreateRules.MaxAttributeLength);
        var taste = ItemFullRules.Resolve(Kind("Taste"), request.Taste, stored.Taste, ItemCreateRules.MaxAttributeLength);
        var color = ItemFullRules.Resolve(Kind("Color"), request.Color, stored.Color, ItemCreateRules.MaxAttributeLength);
        var size = ItemFullRules.Resolve(Kind("Size"), request.Size, stored.Size, ItemCreateRules.MaxAttributeLength);
        var packing = ItemFullRules.Resolve(Kind("Packing"), request.Packing, stored.Packing, ItemCreateRules.MaxAttributeLength);
        var classification = ItemFullRules.Resolve(Kind("Category"), request.Classification, stored.Classification, ItemCreateRules.MaxClassificationLength);
        var origin = ItemFullRules.Resolve(Kind("CountryOfOrigin"), request.CountryOfOrigin, stored.CountryOfOrigin, ItemCreateRules.MaxAttributeLength);
        var supplier = ItemFullRules.Resolve(Kind("Supplier"), request.DefaultSupplier, stored.DefaultSupplier, ItemCreateRules.MaxSupplierLength);

        var pending = new List<PendingLog>();
        byte[]? rowVersion;
        await using (var update = new SqlCommand(
            """
            UPDATE dbo.Items
            SET ItemName = @name,
                ItemNameSearchStrict = @strict,
                ItemNameSearchLoose = @loose,
                ItemType = @type,
                Manufacturer = @manufacturer,
                Taste = @taste,
                Color = @color,
                Size = @size,
                Packing = @packing,
                Classification = @classification,
                CountryOfOrigin = @origin,
                NameIsManual = @manual,
                DefaultSupplier = @supplier,
                IsActive = @active,
                IsProhibited = @prohibited,
                IsPublishedOnline = @published,
                UpdatedByUserID = @user,
                UpdatedAt = SYSUTCDATETIME()
            OUTPUT inserted.RowVersion
            WHERE ItemID = @id AND RowVersion = @version;
            """,
            connection,
            transaction))
        {
            update.Parameters.AddWithValue("@id", itemId);
            update.Parameters.Add("@version", SqlDbType.Binary, 8).Value = version;
            update.Parameters.Add("@name", SqlDbType.NVarChar, 500).Value = name;
            update.Parameters.Add("@strict", SqlDbType.NVarChar, 500).Value = ArabicSearchNormalizer.NormalizeStrict(name);
            update.Parameters.Add("@loose", SqlDbType.NVarChar, 500).Value = ArabicSearchNormalizer.NormalizeLoose(name);
            update.Parameters.Add("@type", SqlDbType.NVarChar, 100).Value = Db(itemType);
            update.Parameters.Add("@manufacturer", SqlDbType.NVarChar, 100).Value = Db(manufacturer);
            update.Parameters.Add("@taste", SqlDbType.NVarChar, 100).Value = Db(taste);
            update.Parameters.Add("@color", SqlDbType.NVarChar, 100).Value = Db(color);
            update.Parameters.Add("@size", SqlDbType.NVarChar, 100).Value = Db(size);
            update.Parameters.Add("@packing", SqlDbType.NVarChar, 100).Value = Db(packing);
            update.Parameters.Add("@classification", SqlDbType.NVarChar, 200).Value = Db(classification);
            update.Parameters.Add("@origin", SqlDbType.NVarChar, 100).Value = Db(origin);
            update.Parameters.Add("@manual", SqlDbType.Bit).Value = request.NameIsManual;
            update.Parameters.Add("@supplier", SqlDbType.NVarChar, 200).Value = Db(supplier);
            update.Parameters.Add("@active", SqlDbType.Bit).Value = request.IsActive;
            update.Parameters.Add("@prohibited", SqlDbType.Bit).Value = request.IsProhibited;
            update.Parameters.Add("@published", SqlDbType.Bit).Value = request.IsPublishedOnline;
            update.Parameters.Add("@user", SqlDbType.UniqueIdentifier).Value = caller.UserId;
            rowVersion = await update.ExecuteScalarAsync(cancellationToken) as byte[];
        }

        if (rowVersion is null)
        {
            throw new ItemEditException(StatusCodes.Status409Conflict, ItemEditing.ConflictMessage);
        }

        pending.Add(new PendingLog("Items", itemId, "Update", CentralChangeApply.Serialize(new
        {
            itemNumber = stored.ItemNumber,
            itemName = name,
            nameIsManual = request.NameIsManual,
            itemType,
            manufacturer,
            taste,
            color,
            size,
            packing,
            classification,
            countryOfOrigin = origin,
            defaultSupplier = supplier,
            isActive = request.IsActive,
            isProhibited = request.IsProhibited,
            isPublishedOnline = request.IsPublishedOnline,
        })));

        // الوحدة: صف في ItemUnits فقط حين تكون الوحدة الداخلية صنفاً آخر.
        var currentUnit = await ReadOtherUnitAsync(connection, transaction, itemId, cancellationToken);
        var otherNumber = ItemFullRules.OtherUnitNumber(stored.ItemNumber, request.InternalUnitItemNumber);
        (Guid Id, string Number, string Name)? inner = null;
        if (otherNumber is not null)
        {
            await using var lookup = new SqlCommand("SELECT ItemID, ItemNumber, ItemName FROM dbo.Items WHERE ItemNumber = @number;", connection, transaction);
            lookup.Parameters.Add("@number", SqlDbType.NVarChar, 100).Value = otherNumber;
            await using var reader = await lookup.ExecuteReaderAsync(cancellationToken);
            if (!await reader.ReadAsync(cancellationToken))
            {
                throw new ItemEditException(StatusCodes.Status400BadRequest, $"رقم الوحدة الأساسية {otherNumber} غير موجود.");
            }

            inner = (reader.GetGuid(0), reader.GetString(1), reader.GetString(2));
        }

        var unitChanged = inner is { } wanted
            ? currentUnit is null || currentUnit.InternalUnitItemId != wanted.Id || currentUnit.UnitsPerPackage != request.UnitsPerPackage
            : currentUnit is not null;
        if (unitChanged)
        {
            await RejectUnitChangeWithStockAsync(connection, transaction, itemId, cancellationToken);
            pending.Add(await WriteUnitAsync(connection, transaction, itemId, currentUnit, inner, request.UnitsPerPackage, cancellationToken));
        }

        // الأسعار الافتراضية للشركة (BranchID NULL): تُكتب فقط المتغيّرة.
        var priceTypes = await ReadPriceTypeIdsAsync(connection, transaction, cancellationToken);
        pending.AddRange(await WriteDefaultPricesAsync(connection, transaction, itemId, prices, priceTypes, cancellationToken));

        // التكلفة: للمدير والمشرف فقط، لكل فروع المنشأة النشطة (كما في الإنشاء وفواتير الشراء).
        if (costAllowed && request.UnitCost is decimal cost)
        {
            var businessId = await BusinessOfAsync(connection, transaction, caller.BranchId, cancellationToken);
            var currentCost = await BranchCostAsync(connection, transaction, caller.BranchId, itemId, cancellationToken);
            if (currentCost != cost)
            {
                await SetCostAsync(connection, transaction, itemId, businessId, cost, cancellationToken);
                pending.Add(new PendingLog("ItemCosts", itemId, "Upsert", CentralChangeApply.Serialize(new
                {
                    unitCost = cost,
                    seedMissing = true,
                    businessId,
                })));
            }

            // قرار المالك (24 ديسمبر): تغيير التكلفة من أي بطاقة يعدّل كل الوحدات المرتبطة، الداخلية والخارجية.
            // الحفظ دون تغيير التكلفة الظاهرة لا يلمس الوحدات الأخرى.
            if (cost != shownCost || (unitChanged && inner is not null))
            {
                pending.AddRange(await WriteLinkedCostsAsync(connection, transaction, itemId, businessId, cost, cancellationToken));
            }
        }

        await WriteInventoryClassAsync(connection, transaction, stored.ItemNumber, important, page, callerName, cancellationToken);
        var changes = await FlushLogsAsync(connection, transaction, pending, caller.UserId, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return new ItemUpdateResult(RowVersions.Format(rowVersion), changes);
    }

    private static async Task<StoredFull?> ReadStoredAsync(SqlConnection connection, SqlTransaction transaction, Guid itemId, CancellationToken cancellationToken)
    {
        await using var command = new SqlCommand(
            """
            SELECT ItemNumber, ItemType, Manufacturer, Taste, Color, Size, Packing, Classification, CountryOfOrigin, DefaultSupplier
            FROM dbo.Items WITH (UPDLOCK)
            WHERE ItemID = @item;
            """,
            connection,
            transaction);
        command.Parameters.AddWithValue("@item", itemId);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken))
        {
            return null;
        }

        string? Text(int index) => reader.IsDBNull(index) ? null : reader.GetString(index);
        return new StoredFull(reader.GetString(0), Text(1), Text(2), Text(3), Text(4), Text(5), Text(6), Text(7), Text(8), Text(9));
    }

    private static async Task<StoredUnit?> ReadOtherUnitAsync(SqlConnection connection, SqlTransaction? transaction, Guid itemId, CancellationToken cancellationToken)
    {
        await using var command = new SqlCommand(
            """
            SELECT TOP (1) unit.ItemUnitID, unit.UnitsPerPackage, unit.InternalUnitItemID, unit.InternalUnitItemNumber,
                   COALESCE(innerItem.ItemName, unit.InternalUnitItemName)
            FROM dbo.ItemUnits AS unit
            LEFT JOIN dbo.Items AS innerItem ON innerItem.ItemID = unit.InternalUnitItemID
            WHERE unit.ItemID = @item AND unit.IsActive = 1 AND unit.InternalUnitItemID IS NOT NULL AND unit.InternalUnitItemID <> unit.ItemID
            ORDER BY unit.UpdatedAt DESC;
            """,
            connection,
            transaction);
        command.Parameters.AddWithValue("@item", itemId);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken)
            ? new StoredUnit(
                reader.GetGuid(0),
                reader.GetDecimal(1),
                reader.IsDBNull(2) ? null : reader.GetGuid(2),
                reader.IsDBNull(3) ? null : reader.GetString(3),
                reader.IsDBNull(4) ? null : reader.GetString(4))
            : null;
    }

    private static async Task RejectUnitChangeWithStockAsync(SqlConnection connection, SqlTransaction transaction, Guid itemId, CancellationToken cancellationToken)
    {
        await using var command = new SqlCommand(
            """
            SELECT COUNT(*)
            FROM dbo.BranchStockBalances
            WHERE ItemID = @item AND IsQuantityInitialized = 1 AND OnHandQuantity IS NOT NULL AND OnHandQuantity <> 0;
            """,
            connection,
            transaction);
        command.Parameters.AddWithValue("@item", itemId);
        if ((int)(await command.ExecuteScalarAsync(cancellationToken) ?? 0) > 0)
        {
            throw new ItemEditException(StatusCodes.Status409Conflict, "لا يمكن تغيير وحدة صنف له رصيد في المخزون. صفّر رصيده بالجرد أولاً.");
        }
    }

    private static async Task<PendingLog> WriteUnitAsync(
        SqlConnection connection,
        SqlTransaction transaction,
        Guid itemId,
        StoredUnit? current,
        (Guid Id, string Number, string Name)? inner,
        decimal unitsPerPackage,
        CancellationToken cancellationToken)
    {
        if (inner is not { } unit)
        {
            await using var off = new SqlCommand(
                "UPDATE dbo.ItemUnits SET IsActive = 0, UpdatedAt = SYSUTCDATETIME() WHERE ItemUnitID = @unit;",
                connection,
                transaction);
            off.Parameters.AddWithValue("@unit", current!.ItemUnitId);
            await off.ExecuteNonQueryAsync(cancellationToken);
            return new PendingLog("ItemUnits", itemId, "Update", CentralChangeApply.Serialize(new
            {
                units = new[]
                {
                    new
                    {
                        itemUnitId = current.ItemUnitId,
                        unitsPerPackage = current.UnitsPerPackage,
                        internalUnitItemId = current.InternalUnitItemId,
                        internalUnitItemNumber = current.InternalUnitItemNumber,
                        internalUnitItemName = (string?)null,
                        isBaseUnit = false,
                        isActive = false,
                    },
                },
            }));
        }

        var unitId = current?.ItemUnitId ?? Guid.NewGuid();
        await using (var write = new SqlCommand(
            current is null
                ? """
                  INSERT INTO dbo.ItemUnits
                      (ItemUnitID, ItemID, UnitsPerPackage, InternalUnitItemID, InternalUnitItemNumber, InternalUnitItemName, IsBaseUnit, IsActive, CreatedAt, UpdatedAt)
                  VALUES
                      (@unit, @item, @factor, @internal, @number, @name, 0, 1, SYSUTCDATETIME(), SYSUTCDATETIME());
                  """
                : """
                  UPDATE dbo.ItemUnits
                  SET UnitsPerPackage = @factor, InternalUnitItemID = @internal, InternalUnitItemNumber = @number,
                      InternalUnitItemName = @name, IsActive = 1, UpdatedAt = SYSUTCDATETIME()
                  WHERE ItemUnitID = @unit;
                  """,
            connection,
            transaction))
        {
            write.Parameters.AddWithValue("@unit", unitId);
            write.Parameters.AddWithValue("@item", itemId);
            write.Parameters.AddWithValue("@factor", unitsPerPackage);
            write.Parameters.AddWithValue("@internal", unit.Id);
            write.Parameters.AddWithValue("@number", unit.Number);
            write.Parameters.AddWithValue("@name", unit.Name);
            await write.ExecuteNonQueryAsync(cancellationToken);
        }

        return new PendingLog("ItemUnits", itemId, "Update", CentralChangeApply.Serialize(new
        {
            units = new[]
            {
                new
                {
                    itemUnitId = unitId,
                    unitsPerPackage,
                    internalUnitItemId = (Guid?)unit.Id,
                    internalUnitItemNumber = (string?)unit.Number,
                    internalUnitItemName = (string?)unit.Name,
                    isBaseUnit = false,
                    isActive = true,
                },
            },
        }));
    }

    /// <summary>
    /// الأسعار الافتراضية للشركة (BranchID NULL) بطلب واحد: يُقرأ الحالي ثم يُكتب المتغيّر فقط في دفعة واحدة.
    /// </summary>
    private static async Task<List<PendingLog>> WriteDefaultPricesAsync(
        SqlConnection connection,
        SqlTransaction transaction,
        Guid itemId,
        IReadOnlyList<CreateItemPrice> prices,
        IReadOnlyDictionary<string, Guid> priceTypes,
        CancellationToken cancellationToken)
    {
        var current = new Dictionary<Guid, decimal>();
        await using (var read = new SqlCommand(
            "SELECT PriceTypeID, Price FROM dbo.ItemPrices WHERE ItemID = @item AND BranchID IS NULL AND IsActive = 1;",
            connection,
            transaction))
        {
            read.Parameters.AddWithValue("@item", itemId);
            await using var reader = await read.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                current[reader.GetGuid(0)] = reader.GetDecimal(1);
            }
        }

        var logs = new List<PendingLog>();
        await using var write = new SqlCommand { Connection = connection, Transaction = transaction };
        write.Parameters.AddWithValue("@item", itemId);
        var sql = new System.Text.StringBuilder();
        for (var index = 0; index < prices.Count; index++)
        {
            var price = prices[index];
            if (!priceTypes.TryGetValue(price.PriceCode, out var typeId))
            {
                throw new ItemEditException(StatusCodes.Status400BadRequest, $"نوع السعر {price.PriceCode} غير موجود.");
            }

            if (current.TryGetValue(typeId, out var stored) && stored == price.Price)
            {
                continue;
            }

            sql.Append($"UPDATE dbo.ItemPrices SET Price = @price{index}, IsActive = 1, UpdatedAt = SYSUTCDATETIME() WHERE ItemID = @item AND PriceTypeID = @type{index} AND BranchID IS NULL;\n");
            sql.Append($"IF @@ROWCOUNT = 0 INSERT INTO dbo.ItemPrices (ItemPriceID, ItemID, PriceTypeID, BranchID, Price, IsActive, CreatedAt, UpdatedAt) VALUES (NEWID(), @item, @type{index}, NULL, @price{index}, 1, SYSUTCDATETIME(), SYSUTCDATETIME());\n");
            write.Parameters.AddWithValue($"@type{index}", typeId);
            var amount = write.Parameters.Add($"@price{index}", SqlDbType.Decimal);
            amount.Precision = 19;
            amount.Scale = 4;
            amount.Value = price.Price;
            logs.Add(new PendingLog("ItemPrices", itemId, "Update", CentralChangeApply.Serialize(new
            {
                priceTypeId = typeId,
                priceCode = price.PriceCode,
                price = price.Price,
                isActive = true,
            })));
        }

        if (sql.Length > 0)
        {
            write.CommandText = sql.ToString();
            await write.ExecuteNonQueryAsync(cancellationToken);
        }

        return logs;
    }

    /// <summary>يكتب تكلفة كل الوحدات المرتبطة في فروع المنشأة، ويعيد قيود المزامنة التي توصلها إلى الفروع.</summary>
    private static async Task<List<PendingLog>> WriteLinkedCostsAsync(
        SqlConnection connection,
        SqlTransaction transaction,
        Guid itemId,
        Guid? businessId,
        decimal cost,
        CancellationToken cancellationToken)
    {
        var logs = new List<PendingLog>();
        foreach (var (unitId, unitCost) in LinkedUnitCosts.For(itemId, cost, await ReadUnitLinksAsync(connection, transaction, cancellationToken)))
        {
            await SetCostAsync(connection, transaction, unitId, businessId, unitCost, cancellationToken);
            logs.Add(new PendingLog("ItemCosts", unitId, "Upsert", CentralChangeApply.Serialize(new
            {
                unitCost,
                seedMissing = true,
                businessId,
            })));
        }

        return logs;
    }

    private static async Task<List<StockUnitLink>> ReadUnitLinksAsync(SqlConnection connection, SqlTransaction? transaction, CancellationToken cancellationToken)
    {
        // READCOMMITTED: المعاملة Serializable، وقراءة الجدول كله بها تقفله على بقية الأجهزة.
        await using var command = new SqlCommand(
            """
            SELECT ItemID, InternalUnitItemID, UnitsPerPackage
            FROM dbo.ItemUnits WITH (READCOMMITTED)
            WHERE IsActive = 1 AND InternalUnitItemID IS NOT NULL AND UnitsPerPackage > 0;
            """,
            connection,
            transaction);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        var links = new List<StockUnitLink>();
        while (await reader.ReadAsync(cancellationToken))
        {
            links.Add(new StockUnitLink(reader.GetGuid(0), reader.GetGuid(1), reader.GetDecimal(2)));
        }

        return links;
    }

    private static async Task<Guid?> BusinessOfAsync(SqlConnection connection, SqlTransaction transaction, Guid branchId, CancellationToken cancellationToken)
    {
        await using var command = new SqlCommand("SELECT BusinessID FROM dbo.Branches WHERE BranchID = @branch;", connection, transaction);
        command.Parameters.AddWithValue("@branch", branchId);
        return await command.ExecuteScalarAsync(cancellationToken) as Guid?;
    }

    private static async Task<decimal?> BranchCostAsync(SqlConnection connection, SqlTransaction transaction, Guid branchId, Guid itemId, CancellationToken cancellationToken)
    {
        await using var command = new SqlCommand(
            """
            SELECT COALESCE(
                (SELECT TOP (1) UnitCost FROM dbo.ItemBranchInventory WHERE BranchID = @branch AND ItemID = @item AND UnitCost IS NOT NULL),
                (SELECT TOP (1) UnitCost FROM dbo.BranchStockBalances WHERE BranchID = @branch AND ItemID = @item AND UnitCost IS NOT NULL));
            """,
            connection,
            transaction);
        command.Parameters.AddWithValue("@branch", branchId);
        command.Parameters.AddWithValue("@item", itemId);
        return await command.ExecuteScalarAsync(cancellationToken) as decimal?;
    }

    private static async Task<(bool Important, int? Page)> ReadInventoryClassAsync(
        SqlConnection connection,
        SqlTransaction? transaction,
        string itemNumber,
        CancellationToken cancellationToken)
    {
        await using var command = new SqlCommand(
            """
            IF OBJECT_ID(N'dbo.ItemInventorySettings', N'U') IS NULL
                SELECT CAST(0 AS bit), CAST(NULL AS int);
            ELSE
                EXEC sp_executesql
                    N'SELECT ISNULL(MAX(CAST(IsImportant AS int)), 0), MAX(CAST(InventoryPage AS int)) FROM dbo.ItemInventorySettings WHERE ItemNumber = @number;',
                    N'@number nvarchar(100)',
                    @number;
            """,
            connection,
            transaction);
        command.Parameters.Add("@number", SqlDbType.NVarChar, 100).Value = itemNumber;
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken))
        {
            return (false, null);
        }

        var important = Convert.ToInt32(reader.GetValue(0), System.Globalization.CultureInfo.InvariantCulture) == 1;
        int? page = reader.IsDBNull(1) ? null : Convert.ToInt32(reader.GetValue(1), System.Globalization.CultureInfo.InvariantCulture);
        return (important, page is 0 ? null : page);
    }

    private static async Task WriteInventoryClassAsync(
        SqlConnection connection,
        SqlTransaction transaction,
        string itemNumber,
        bool important,
        byte? page,
        string? callerName,
        CancellationToken cancellationToken)
    {
        await using var command = new SqlCommand(
            """
            IF OBJECT_ID(N'dbo.ItemInventorySettings', N'U') IS NOT NULL
                EXEC sp_executesql
                    N'UPDATE dbo.ItemInventorySettings
                      SET IsImportant = @important, InventoryPage = @page, UpdatedAt = SYSUTCDATETIME(), UpdatedByName = @by
                      WHERE ItemNumber = @number AND (IsImportant <> @important OR ISNULL(InventoryPage, 0) <> ISNULL(@page, 0));
                      IF NOT EXISTS (SELECT 1 FROM dbo.ItemInventorySettings WHERE ItemNumber = @number) AND (@important = 1 OR @page IS NOT NULL)
                          INSERT INTO dbo.ItemInventorySettings (ItemNumber, IsImportant, InventoryPage, UpdatedAt, UpdatedByName)
                          VALUES (@number, @important, @page, SYSUTCDATETIME(), @by);',
                    N'@number nvarchar(100), @important bit, @page tinyint, @by nvarchar(200)',
                    @number, @important, @page, @by;
            """,
            connection,
            transaction);
        command.Parameters.Add("@number", SqlDbType.NVarChar, 100).Value = itemNumber;
        command.Parameters.Add("@important", SqlDbType.Bit).Value = important;
        command.Parameters.Add("@page", SqlDbType.TinyInt).Value = (object?)page ?? DBNull.Value;
        command.Parameters.Add("@by", SqlDbType.NVarChar, 200).Value = string.IsNullOrWhiteSpace(callerName)
            ? DBNull.Value
            : callerName.Length > 200 ? callerName[..200] : (object)callerName;
        await command.ExecuteNonQueryAsync(cancellationToken);
    }
}
