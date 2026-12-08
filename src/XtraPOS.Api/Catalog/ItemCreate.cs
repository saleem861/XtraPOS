using System.Data;
using Microsoft.Data.SqlClient;
using XtraPOS.Api.Security;
using XtraPOS.Api.Sync;

namespace XtraPOS.Api.Catalog;

// «إضافة صنف» وقوائم خصائص الأصناف. الكتابة على قاعدة الهدف (المركز، أو قاعدة الفرع المستقل)،
// وكل تغيير يُسجَّل في SyncChangeLog لتأخذه الفروع. نفس الجداول في كل قاعدة (ترحيل مركز 052 = فرع 063).

public sealed class CreateItemRequest
{
    public Guid? RequestId { get; set; }
    public string? ItemNumber { get; set; }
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

public sealed record CreateItemPrice(string PriceCode, decimal Price);

public sealed record CreateItemResponse(Guid ItemId, string ItemNumber, string ItemName, bool Existing);

public sealed record ItemAttributeValueView(Guid AttributeValueId, string Value, string? ValueEnglish, bool ExcludeFromName, int SortOrder);

public sealed record ItemAttributeKindView(
    string KindCode,
    string DisplayName,
    int? NameOrder,
    bool IsRequired,
    int SortOrder,
    IReadOnlyList<ItemAttributeValueView> Values);

public sealed record ItemPriceTypeView(string PriceCode, string PriceName, int SortOrder);

public sealed record ItemCreateSetup(
    string SuggestedNumber,
    IReadOnlyList<ItemAttributeKindView> Kinds,
    IReadOnlyList<ItemPriceTypeView> PriceTypes);

public sealed class AddAttributeValueRequest
{
    public string? Value { get; set; }
}

public sealed record ItemCatalogChange(string EntityType, Guid EntityId, long Sequence, string Payload);

public sealed record ItemCreateResult(CreateItemResponse Response, IReadOnlyList<ItemCatalogChange> Changes);

public sealed record AttributeValueResult(ItemAttributeValueView Value, IReadOnlyList<ItemCatalogChange> Changes);

/// <summary>قواعد «إضافة صنف» بلا قاعدة بيانات، ليسهل اختبارها.</summary>
public static class ItemCreateRules
{
    public const string RetailPriceCode = "Price0";
    public const int MaxItemNumberLength = 100;
    public const int MaxItemNameLength = 500;
    public const int MaxAttributeLength = 100;
    public const int MaxClassificationLength = 200;
    public const int MaxSupplierLength = 200;

    private static readonly HashSet<string> ExcludedWords = new(StringComparer.Ordinal) { "عام", "عادي" };

    public static bool ExcludeFromNameByDefault(string value) => ExcludedWords.Contains(value.Trim());

    /// <summary>رسالة مفهومة بدل خطأ SQL الخام. 207 و208 يعنيان أن الترحيل لم يُطبَّق بعد.</summary>
    public static string DatabaseFailureMessage(int sqlNumber, bool writesToCentral)
    {
        if (sqlNumber is 207 or 208)
        {
            return writesToCentral
                ? "قاعدة المركز لم تُحدَّث بعد لإضافة الأصناف. انشر نسخة المركز أولاً ثم أعد المحاولة."
                : "قاعدة هذا الجهاز لم تُحدَّث بعد لإضافة الأصناف. حدّث البرنامج ثم أعد المحاولة.";
        }

        return $"تعذر حفظ الصنف في قاعدة البيانات ({sqlNumber}).";
    }

    /// <summary>زر «اقترح»: أول رقم يُبحث عنه 400 (كالقديم).</summary>
    public const long FirstSuggestedNumber = 400;

    /// <summary>بداية البحث عن رقم متاح: 400 في أول نقرة، وبعدها ما بعد الرقم الظاهر.</summary>
    public static long NumberSearchStart(long? after) =>
        after is long current && current >= FirstSuggestedNumber ? current + 1 : FirstSuggestedNumber;

    /// <summary>تكلفة الوحدة الداخلية = تكلفة العبوة ÷ عدد الوحدات (قرار المالك: تُستبدل دائماً).</summary>
    public static decimal InternalUnitCost(decimal packageCost, decimal unitsPerPackage) =>
        unitsPerPackage <= 0 ? packageCost : decimal.Round(packageCost / unitsPerPackage, 4, MidpointRounding.AwayFromZero);

    /// <summary>الرقم المقترح: أعلى رقم صنف رقمي صافٍ + 1، أو 1 إن لم يوجد.</summary>
    public static string NextNumber(long? maxNumeric) => maxNumeric is long max && max >= 0 ? (max + 1).ToString(System.Globalization.CultureInfo.InvariantCulture) : "1";

    public static string CleanNumber(string? value)
    {
        var text = ArabicSearchNormalizer.NormalizeDigits(value ?? "").Trim();
        if (text.Length == 0)
        {
            throw new ItemEditException(StatusCodes.Status400BadRequest, "اكتب رقم الصنف.");
        }

        if (text.Length > MaxItemNumberLength)
        {
            throw new ItemEditException(StatusCodes.Status400BadRequest, "رقم الصنف أطول من المسموح.");
        }

        return text;
    }

    public static string CleanName(string? value)
    {
        var text = string.Join(' ', (value ?? "").Split(' ', StringSplitOptions.RemoveEmptyEntries));
        if (text.Length == 0)
        {
            throw new ItemEditException(StatusCodes.Status400BadRequest, "اسم الصنف فارغ. اختر الخصائص أو اكتب الاسم.");
        }

        if (text.Length > MaxItemNameLength)
        {
            throw new ItemEditException(StatusCodes.Status400BadRequest, "اسم الصنف أطول من المسموح.");
        }

        return text;
    }

    public static string? CleanAttribute(string? value, int maxLength)
    {
        var text = string.Join(' ', (value ?? "").Split(' ', StringSplitOptions.RemoveEmptyEntries));
        if (text.Length == 0)
        {
            return null;
        }

        if (text.Length > maxLength)
        {
            throw new ItemEditException(StatusCodes.Status400BadRequest, $"القيمة «{text}» أطول من المسموح.");
        }

        return text;
    }

    public static IReadOnlyList<CreateItemPrice> CleanPrices(IReadOnlyList<CreateItemPrice>? prices)
    {
        var result = new List<CreateItemPrice>();
        foreach (var price in prices ?? [])
        {
            var code = (price.PriceCode ?? "").Trim();
            if (code.Length == 0)
            {
                continue;
            }

            if (price.Price < 0)
            {
                throw new ItemEditException(StatusCodes.Status400BadRequest, "السعر لا يكون سالباً.");
            }

            if (result.Any(existing => string.Equals(existing.PriceCode, code, StringComparison.Ordinal)))
            {
                throw new ItemEditException(StatusCodes.Status400BadRequest, "نوع السعر مكرر.");
            }

            result.Add(new CreateItemPrice(code, decimal.Round(price.Price, 4)));
        }

        var retail = result.FirstOrDefault(price => price.PriceCode == RetailPriceCode);
        if (retail is null || retail.Price <= 0)
        {
            throw new ItemEditException(StatusCodes.Status400BadRequest, "اكتب السعر العادي.");
        }

        return result;
    }

    public static (bool Important, byte? Page) CleanInventoryClass(bool important, int? page)
    {
        if (important)
        {
            return (true, null);
        }

        if (page is null or 0)
        {
            return (false, null);
        }

        if (page is < 1 or > 12)
        {
            throw new ItemEditException(StatusCodes.Status400BadRequest, "تصنيف الجرد: صفحة من 1 إلى 12.");
        }

        return (false, (byte)page.Value);
    }

    public static void CheckUnits(decimal unitsPerPackage, decimal? unitCost)
    {
        if (unitsPerPackage <= 0 || unitsPerPackage > 100000)
        {
            throw new ItemEditException(StatusCodes.Status400BadRequest, "عدد الوحدات يجب أن يكون أكبر من صفر.");
        }

        if (unitCost is < 0)
        {
            throw new ItemEditException(StatusCodes.Status400BadRequest, "التكلفة لا تكون سالبة.");
        }
    }

    /// <summary>تطابق قيمة القائمة بالتطبيع العربي: «الضحى» = «الضحي» = « الضحى ».</summary>
    public static ItemAttributeValueView? Match(IEnumerable<ItemAttributeValueView> values, string value)
    {
        var key = ArabicSearchNormalizer.NormalizeStrict(value);
        return values.FirstOrDefault(item => string.Equals(ArabicSearchNormalizer.NormalizeStrict(item.Value), key, StringComparison.Ordinal));
    }
}

public static partial class ItemCatalogStore
{
    private sealed record KindRow(string KindCode, string DisplayName, string ItemColumn, int? NameOrder, bool IsRequired, int SortOrder);

    public static async Task<ItemCreateSetup> ReadSetupAsync(SqlConnection connection, CancellationToken cancellationToken)
    {
        var kinds = await ReadKindsAsync(connection, null, activeOnly: true, cancellationToken);
        var types = new List<ItemPriceTypeView>();
        await using (var command = new SqlCommand(
            "SELECT PriceCode, PriceName, SortOrder FROM dbo.PriceTypes WHERE IsActive = 1 ORDER BY SortOrder, PriceCode;",
            connection))
        await using (var reader = await command.ExecuteReaderAsync(cancellationToken))
        {
            while (await reader.ReadAsync(cancellationToken))
            {
                types.Add(new ItemPriceTypeView(reader.GetString(0), reader.GetString(1), reader.GetInt32(2)));
            }
        }

        return new ItemCreateSetup(await NextNumberAsync(connection, null, cancellationToken), kinds, types);
    }

    public static async Task<string> NextNumberAsync(SqlConnection connection, SqlTransaction? transaction, CancellationToken cancellationToken)
    {
        await using var command = new SqlCommand(
            """
            SELECT MAX(TRY_CAST(ItemNumber AS bigint))
            FROM dbo.Items
            WHERE LEN(ItemNumber) BETWEEN 1 AND 18 AND ItemNumber NOT LIKE N'%[^0-9]%';
            """,
            connection,
            transaction);
        var value = await command.ExecuteScalarAsync(cancellationToken);
        return ItemCreateRules.NextNumber(value is long max ? max : null);
    }

    /// <summary>أول رقم صنف رقمي غير مستعمل ابتداءً من <see cref="ItemCreateRules.NumberSearchStart"/>، باستعلام واحد.</summary>
    public static async Task<string> NextAvailableNumberAsync(SqlConnection connection, long? after, CancellationToken cancellationToken)
    {
        await using var command = new SqlCommand(
            """
            DECLARE @start bigint = @from;
            IF NOT EXISTS (SELECT 1 FROM dbo.Items WHERE ItemNumber = CAST(@start AS nvarchar(100)))
                SELECT @start;
            ELSE
                SELECT TOP (1) used.Value + 1
                FROM (
                    SELECT TRY_CAST(ItemNumber AS bigint) AS Value
                    FROM dbo.Items
                    WHERE LEN(ItemNumber) BETWEEN 1 AND 18 AND ItemNumber NOT LIKE N'%[^0-9]%'
                ) AS used
                WHERE used.Value >= @start
                  AND NOT EXISTS (SELECT 1 FROM dbo.Items AS taken WHERE taken.ItemNumber = CAST(used.Value + 1 AS nvarchar(100)))
                ORDER BY used.Value;
            """,
            connection);
        command.Parameters.Add("@from", SqlDbType.BigInt).Value = ItemCreateRules.NumberSearchStart(after);
        var value = await command.ExecuteScalarAsync(cancellationToken);
        return Convert.ToInt64(value, System.Globalization.CultureInfo.InvariantCulture).ToString(System.Globalization.CultureInfo.InvariantCulture);
    }

    public static async Task<ItemCreateResult> CreateAsync(
        SqlConnection connection,
        CentralCaller caller,
        string? callerName,
        CreateItemRequest request,
        CancellationToken cancellationToken)
    {
        var number = ItemCreateRules.CleanNumber(request.ItemNumber);
        var name = ItemCreateRules.CleanName(request.ItemName);
        var prices = ItemCreateRules.CleanPrices(request.Prices);
        var (important, page) = ItemCreateRules.CleanInventoryClass(request.InventoryImportant, request.InventoryPage);
        ItemCreateRules.CheckUnits(request.UnitsPerPackage, request.UnitCost);

        await using var transaction = (SqlTransaction)await connection.BeginTransactionAsync(IsolationLevel.Serializable, cancellationToken);
        await AuthorizeAsync(connection, transaction, caller, [PermissionCodes.ItemsCreate], cancellationToken);

        if (request.RequestId is Guid requestId && await FindByRequestAsync(connection, transaction, requestId, cancellationToken) is { } existing)
        {
            await transaction.CommitAsync(cancellationToken);
            return new ItemCreateResult(existing with { Existing = true }, []);
        }

        await using (var taken = new SqlCommand("SELECT COUNT(*) FROM dbo.Items WITH (UPDLOCK, HOLDLOCK) WHERE ItemNumber = @number;", connection, transaction))
        {
            taken.Parameters.Add("@number", SqlDbType.NVarChar, 100).Value = number;
            if ((int)(await taken.ExecuteScalarAsync(cancellationToken) ?? 0) > 0)
            {
                throw new ItemEditException(StatusCodes.Status409Conflict, $"رقم الصنف {number} محجوز لصنف آخر. اختر رقماً آخر.");
            }
        }

        var kinds = await ReadKindsAsync(connection, transaction, activeOnly: true, cancellationToken);
        string? Pick(string kind, string? raw, int maxLength)
        {
            var value = ItemCreateRules.CleanAttribute(raw, maxLength);
            var definition = kinds.FirstOrDefault(item => item.KindCode == kind);
            if (definition is null)
            {
                return value; // قائمة أوقفها المدير: تُحفظ القيمة كما كُتبت.
            }

            if (value is null)
            {
                if (definition.IsRequired)
                {
                    throw new ItemEditException(StatusCodes.Status400BadRequest, $"اختر {definition.DisplayName}.");
                }

                return null;
            }

            return ItemCreateRules.Match(definition.Values, value)?.Value
                ?? throw new ItemEditException(StatusCodes.Status400BadRequest, $"«{value}» غير موجودة في قائمة {definition.DisplayName}. أضفها بزر «+» أولاً.");
        }

        var itemType = Pick("Type", request.ItemType, ItemCreateRules.MaxAttributeLength);
        var manufacturer = Pick("Manufacturer", request.Manufacturer, ItemCreateRules.MaxAttributeLength);
        var taste = Pick("Taste", request.Taste, ItemCreateRules.MaxAttributeLength);
        var color = Pick("Color", request.Color, ItemCreateRules.MaxAttributeLength);
        var size = Pick("Size", request.Size, ItemCreateRules.MaxAttributeLength);
        var packing = Pick("Packing", request.Packing, ItemCreateRules.MaxAttributeLength);
        var classification = Pick("Category", request.Classification, ItemCreateRules.MaxClassificationLength);
        var origin = Pick("CountryOfOrigin", request.CountryOfOrigin, ItemCreateRules.MaxAttributeLength);
        var supplier = Pick("Supplier", request.DefaultSupplier, ItemCreateRules.MaxSupplierLength);

        var itemId = Guid.NewGuid();
        (Guid Id, string Number, string Name)? internalUnit = null;
        var internalNumber = ArabicSearchNormalizer.NormalizeDigits(request.InternalUnitItemNumber ?? "").Trim();
        if (internalNumber.Length > 0 && !string.Equals(internalNumber, number, StringComparison.Ordinal))
        {
            await using var lookup = new SqlCommand("SELECT ItemID, ItemNumber, ItemName FROM dbo.Items WHERE ItemNumber = @number;", connection, transaction);
            lookup.Parameters.Add("@number", SqlDbType.NVarChar, 100).Value = internalNumber;
            await using var reader = await lookup.ExecuteReaderAsync(cancellationToken);
            if (!await reader.ReadAsync(cancellationToken))
            {
                throw new ItemEditException(StatusCodes.Status400BadRequest, $"رقم الوحدة الأساسية {internalNumber} غير موجود.");
            }

            internalUnit = (reader.GetGuid(0), reader.GetString(1), reader.GetString(2));
        }

        var changes = new List<ItemCatalogChange>();
        await using (var insert = new SqlCommand(
            """
            INSERT INTO dbo.Items (
                ItemID, ItemNumber, ItemName, ItemNameSearchStrict, ItemNameSearchLoose,
                ItemType, Manufacturer, Color, Taste, Size, Packing, Classification, CountryOfOrigin, ProductType,
                ParentItemID, IsProhibited, IsPublishedOnline, IsActive, CreatedAt, UpdatedAt)
            VALUES (
                @id, @number, @name, @strict, @loose,
                @type, @manufacturer, @color, @taste, @size, @packing, @classification, @origin, NULL,
                NULL, @prohibited, @published, @active, SYSUTCDATETIME(), SYSUTCDATETIME());
            EXEC sp_executesql
                N'UPDATE dbo.Items
                  SET NameIsManual = @manual, DefaultSupplier = @supplier, CreatedByUserID = @user, UpdatedByUserID = @user, CreateRequestID = @request
                  WHERE ItemID = @id;',
                N'@manual bit, @supplier nvarchar(200), @user uniqueidentifier, @request uniqueidentifier, @id uniqueidentifier',
                @manual, @supplier, @user, @request, @id;
            """,
            connection,
            transaction))
        {
            insert.Parameters.AddWithValue("@id", itemId);
            insert.Parameters.Add("@number", SqlDbType.NVarChar, 100).Value = number;
            insert.Parameters.Add("@name", SqlDbType.NVarChar, 500).Value = name;
            insert.Parameters.AddWithValue("@strict", ArabicSearchNormalizer.NormalizeStrict(name));
            insert.Parameters.AddWithValue("@loose", ArabicSearchNormalizer.NormalizeLoose(name));
            insert.Parameters.Add("@type", SqlDbType.NVarChar, 100).Value = Db(itemType);
            insert.Parameters.AddWithValue("@manufacturer", Db(manufacturer));
            insert.Parameters.AddWithValue("@color", Db(color));
            insert.Parameters.AddWithValue("@taste", Db(taste));
            insert.Parameters.AddWithValue("@size", Db(size));
            insert.Parameters.AddWithValue("@packing", Db(packing));
            insert.Parameters.AddWithValue("@classification", Db(classification));
            insert.Parameters.AddWithValue("@origin", Db(origin));
            insert.Parameters.AddWithValue("@prohibited", request.IsProhibited);
            insert.Parameters.AddWithValue("@published", request.IsPublishedOnline);
            insert.Parameters.AddWithValue("@active", request.IsActive);
            insert.Parameters.AddWithValue("@manual", request.NameIsManual);
            insert.Parameters.Add("@supplier", SqlDbType.NVarChar, 200).Value = Db(supplier);
            insert.Parameters.AddWithValue("@user", caller.UserId);
            insert.Parameters.Add("@request", SqlDbType.UniqueIdentifier).Value = (object?)request.RequestId ?? DBNull.Value;
            await insert.ExecuteNonQueryAsync(cancellationToken);
        }

        changes.Add(await LogAsync(connection, transaction, "Items", itemId, "Insert", CentralChangeApply.Serialize(new
        {
            itemNumber = number,
            itemName = name,
            nameIsManual = request.NameIsManual,
            itemType,
            manufacturer,
            color,
            taste,
            size,
            packing,
            classification,
            countryOfOrigin = origin,
            defaultSupplier = supplier,
            isActive = request.IsActive,
            isProhibited = request.IsProhibited,
            isPublishedOnline = request.IsPublishedOnline,
        }), caller.UserId, cancellationToken));

        if (internalUnit is { } unit)
        {
            var unitId = Guid.NewGuid();
            await using (var insertUnit = new SqlCommand(
                """
                INSERT INTO dbo.ItemUnits
                    (ItemUnitID, ItemID, UnitsPerPackage, InternalUnitItemID, InternalUnitItemNumber, InternalUnitItemName, IsBaseUnit, IsActive, CreatedAt, UpdatedAt)
                VALUES
                    (@unit, @item, @factor, @internal, @number, @name, 0, 1, SYSUTCDATETIME(), SYSUTCDATETIME());
                """,
                connection,
                transaction))
            {
                insertUnit.Parameters.AddWithValue("@unit", unitId);
                insertUnit.Parameters.AddWithValue("@item", itemId);
                insertUnit.Parameters.AddWithValue("@factor", request.UnitsPerPackage);
                insertUnit.Parameters.AddWithValue("@internal", unit.Id);
                insertUnit.Parameters.AddWithValue("@number", unit.Number);
                insertUnit.Parameters.AddWithValue("@name", unit.Name);
                await insertUnit.ExecuteNonQueryAsync(cancellationToken);
            }

            changes.Add(await LogAsync(connection, transaction, "ItemUnits", itemId, "Update", CentralChangeApply.Serialize(new
            {
                units = new[]
                {
                    new
                    {
                        itemUnitId = unitId,
                        unitsPerPackage = request.UnitsPerPackage,
                        internalUnitItemId = unit.Id,
                        internalUnitItemNumber = unit.Number,
                        internalUnitItemName = unit.Name,
                        isBaseUnit = false,
                        isActive = true,
                    },
                },
            }), caller.UserId, cancellationToken));
        }

        foreach (var price in prices)
        {
            Guid priceTypeId;
            await using (var type = new SqlCommand("SELECT PriceTypeID FROM dbo.PriceTypes WHERE PriceCode = @code AND IsActive = 1;", connection, transaction))
            {
                type.Parameters.AddWithValue("@code", price.PriceCode);
                priceTypeId = await type.ExecuteScalarAsync(cancellationToken) is Guid found
                    ? found
                    : throw new ItemEditException(StatusCodes.Status400BadRequest, $"نوع السعر {price.PriceCode} غير موجود.");
            }

            await using (var insertPrice = new SqlCommand(
                """
                INSERT INTO dbo.ItemPrices (ItemPriceID, ItemID, PriceTypeID, BranchID, Price, IsActive, CreatedAt, UpdatedAt)
                VALUES (NEWID(), @item, @type, NULL, @price, 1, SYSUTCDATETIME(), SYSUTCDATETIME());
                """,
                connection,
                transaction))
            {
                insertPrice.Parameters.AddWithValue("@item", itemId);
                insertPrice.Parameters.AddWithValue("@type", priceTypeId);
                insertPrice.Parameters.AddWithValue("@price", price.Price);
                await insertPrice.ExecuteNonQueryAsync(cancellationToken);
            }

            changes.Add(await LogAsync(connection, transaction, "ItemPrices", itemId, "Update", CentralChangeApply.Serialize(new
            {
                priceTypeId,
                priceCode = price.PriceCode,
                price = price.Price,
                isActive = true,
            }), caller.UserId, cancellationToken));
        }

        if (request.UnitCost is decimal cost)
        {
            // القرار 11: التكلفة المكتوبة عند الإضافة تكلفة أولية لكل الفروع النشطة؛ فواتير الشراء تحدّثها لكل فرع.
            var businessId = await SeedCostAsync(connection, transaction, itemId, caller.BranchId, cost, cancellationToken);
            changes.Add(await LogAsync(connection, transaction, "ItemCosts", itemId, "Upsert", CentralChangeApply.Serialize(new
            {
                unitCost = cost,
                seedMissing = true,
                businessId,
            }), caller.UserId, cancellationToken));

            // قرار المالك (8 ديسمبر): تكلفة الوحدة الداخلية تُستبدل دائماً بتكلفة العبوة ÷ عدد الوحدات.
            if (internalUnit is { } inner)
            {
                var innerCost = ItemCreateRules.InternalUnitCost(cost, request.UnitsPerPackage);
                await SetCostAsync(connection, transaction, inner.Id, businessId, innerCost, cancellationToken);
                changes.Add(await LogAsync(connection, transaction, "ItemCosts", inner.Id, "Upsert", CentralChangeApply.Serialize(new
                {
                    unitCost = innerCost,
                    seedMissing = true,
                    businessId,
                }), caller.UserId, cancellationToken));
            }
        }

        if (important || page is not null)
        {
            await using var setting = new SqlCommand(
                """
                IF OBJECT_ID(N'dbo.ItemInventorySettings', N'U') IS NOT NULL
                    EXEC sp_executesql
                        N'UPDATE dbo.ItemInventorySettings
                          SET IsImportant = @important, InventoryPage = @page, UpdatedAt = SYSUTCDATETIME(), UpdatedByName = @by
                          WHERE ItemNumber = @number;
                          IF @@ROWCOUNT = 0
                              INSERT INTO dbo.ItemInventorySettings (ItemNumber, IsImportant, InventoryPage, UpdatedAt, UpdatedByName)
                              VALUES (@number, @important, @page, SYSUTCDATETIME(), @by);',
                        N'@number nvarchar(100), @important bit, @page tinyint, @by nvarchar(200)',
                        @number, @important, @page, @by;
                """,
                connection,
                transaction);
            setting.Parameters.Add("@number", SqlDbType.NVarChar, 100).Value = number;
            setting.Parameters.Add("@important", SqlDbType.Bit).Value = important;
            setting.Parameters.Add("@page", SqlDbType.TinyInt).Value = (object?)page ?? DBNull.Value;
            setting.Parameters.Add("@by", SqlDbType.NVarChar, 200).Value = string.IsNullOrWhiteSpace(callerName)
                ? DBNull.Value
                : callerName.Length > 200 ? callerName[..200] : (object)callerName;
            await setting.ExecuteNonQueryAsync(cancellationToken);
        }

        await transaction.CommitAsync(cancellationToken);
        return new ItemCreateResult(new CreateItemResponse(itemId, number, name, false), changes);
    }

    public static async Task<AttributeValueResult> AddValueAsync(
        SqlConnection connection,
        CentralCaller caller,
        string kindCode,
        string? rawValue,
        CancellationToken cancellationToken)
    {
        await using var transaction = (SqlTransaction)await connection.BeginTransactionAsync(IsolationLevel.Serializable, cancellationToken);
        await AuthorizeAsync(connection, transaction, caller, [PermissionCodes.ItemsCreate, PermissionCodes.ItemsManageLists], cancellationToken);
        var kinds = await ReadKindsAsync(connection, transaction, activeOnly: false, cancellationToken);
        var kind = kinds.FirstOrDefault(item => string.Equals(item.KindCode, kindCode, StringComparison.OrdinalIgnoreCase))
            ?? throw new ItemEditException(StatusCodes.Status404NotFound, "القائمة غير موجودة.");
        var maxLength = kind.KindCode == "Category" ? ItemCreateRules.MaxClassificationLength
            : kind.KindCode == "Supplier" ? ItemCreateRules.MaxSupplierLength
            : ItemCreateRules.MaxAttributeLength;
        var value = ItemCreateRules.CleanAttribute(rawValue, maxLength)
            ?? throw new ItemEditException(StatusCodes.Status400BadRequest, $"اكتب قيمة {kind.DisplayName}.");

        Guid valueId;
        bool reactivate = false;
        var existing = ItemCreateRules.Match(kind.Values, value);
        if (existing is not null)
        {
            valueId = existing.AttributeValueId;
            await using var state = new SqlCommand("SELECT IsActive FROM dbo.ItemAttributeValues WHERE AttributeValueID = @id;", connection, transaction);
            state.Parameters.AddWithValue("@id", valueId);
            if (await state.ExecuteScalarAsync(cancellationToken) is true)
            {
                await transaction.CommitAsync(cancellationToken);
                return new AttributeValueResult(existing, []);
            }

            reactivate = true;
        }
        else
        {
            valueId = Guid.NewGuid();
        }

        await using (var write = new SqlCommand(
            reactivate
                ? """
                  UPDATE dbo.ItemAttributeValues
                  SET IsActive = 1, UpdatedAt = SYSUTCDATETIME(), UpdatedByUserID = @user
                  WHERE AttributeValueID = @id;
                  """
                : """
                  INSERT INTO dbo.ItemAttributeValues
                      (AttributeValueID, KindCode, Value, ExcludeFromName, SortOrder, IsActive, CreatedAt, CreatedByUserID, UpdatedAt, UpdatedByUserID)
                  SELECT @id, @kind, @value, @exclude, ISNULL(MAX(SortOrder), 0) + 10, 1, SYSUTCDATETIME(), @user, SYSUTCDATETIME(), @user
                  FROM dbo.ItemAttributeValues WHERE KindCode = @kind;
                  """,
            connection,
            transaction))
        {
            write.Parameters.AddWithValue("@id", valueId);
            write.Parameters.AddWithValue("@kind", kind.KindCode);
            write.Parameters.Add("@value", SqlDbType.NVarChar, 200).Value = value;
            write.Parameters.AddWithValue("@exclude", ItemCreateRules.ExcludeFromNameByDefault(value));
            write.Parameters.AddWithValue("@user", caller.UserId);
            await write.ExecuteNonQueryAsync(cancellationToken);
        }

        var saved = await ReadValueAsync(connection, transaction, valueId, cancellationToken)
            ?? throw new InvalidOperationException("Attribute value was not saved.");
        var change = await LogAsync(connection, transaction, "ItemAttributeValues", valueId, "Upsert", CentralChangeApply.Serialize(new
        {
            kindCode = kind.KindCode,
            value = saved.View.Value,
            valueEnglish = saved.View.ValueEnglish,
            excludeFromName = saved.View.ExcludeFromName,
            sortOrder = saved.View.SortOrder,
            isActive = true,
        }), caller.UserId, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return new AttributeValueResult(saved.View, [change]);
    }

    /// <summary>تكلفة أولية لكل فرع نشط في منشأة المستخدم؛ يعيد رقم المنشأة ليُقيَّد به التطبيق في الفروع.</summary>
    private static async Task<Guid?> SeedCostAsync(
        SqlConnection connection,
        SqlTransaction transaction,
        Guid itemId,
        Guid callerBranchId,
        decimal cost,
        CancellationToken cancellationToken)
    {
        await using var command = new SqlCommand(
            """
            DECLARE @business uniqueidentifier = (SELECT BusinessID FROM dbo.Branches WHERE BranchID = @branch);
            IF OBJECT_ID(N'dbo.BranchStockBalances', N'U') IS NOT NULL
                INSERT INTO dbo.BranchStockBalances (BranchID, ItemID, OnHandQuantity, IsQuantityInitialized, UnitCost, CreatedAt, UpdatedAt)
                SELECT branch.BranchID, @item, NULL, 0, @cost, SYSUTCDATETIME(), SYSUTCDATETIME()
                FROM dbo.Branches AS branch
                WHERE branch.IsActive = 1
                  AND branch.BusinessID = @business
                  AND NOT EXISTS (SELECT 1 FROM dbo.BranchStockBalances AS balance WHERE balance.BranchID = branch.BranchID AND balance.ItemID = @item);
            SELECT @business;
            """,
            connection,
            transaction);
        command.Parameters.AddWithValue("@item", itemId);
        command.Parameters.AddWithValue("@branch", callerBranchId);
        command.Parameters.AddWithValue("@cost", cost);
        return await command.ExecuteScalarAsync(cancellationToken) as Guid?;
    }

    /// <summary>يضبط تكلفة صنف قائم في كل فروع المنشأة النشطة (يستبدل الموجودة وينشئ الناقصة).</summary>
    public static async Task SetCostAsync(
        SqlConnection connection,
        SqlTransaction transaction,
        Guid itemId,
        Guid? businessId,
        decimal cost,
        CancellationToken cancellationToken)
    {
        await using var command = new SqlCommand(
            """
            IF OBJECT_ID(N'dbo.BranchStockBalances', N'U') IS NOT NULL
            BEGIN
                UPDATE balance SET UnitCost = @cost, UpdatedAt = SYSUTCDATETIME()
                FROM dbo.BranchStockBalances AS balance
                INNER JOIN dbo.Branches AS branch ON branch.BranchID = balance.BranchID
                WHERE balance.ItemID = @item AND (@business IS NULL OR branch.BusinessID = @business);

                INSERT INTO dbo.BranchStockBalances (BranchID, ItemID, OnHandQuantity, IsQuantityInitialized, UnitCost, CreatedAt, UpdatedAt)
                SELECT branch.BranchID, @item, NULL, 0, @cost, SYSUTCDATETIME(), SYSUTCDATETIME()
                FROM dbo.Branches AS branch
                WHERE branch.IsActive = 1
                  AND (@business IS NULL OR branch.BusinessID = @business)
                  AND NOT EXISTS (SELECT 1 FROM dbo.BranchStockBalances AS existing WHERE existing.BranchID = branch.BranchID AND existing.ItemID = @item);
            END;
            IF OBJECT_ID(N'dbo.ItemBranchInventory', N'U') IS NOT NULL
                EXEC sp_executesql
                    N'UPDATE inventory SET UnitCost = @cost, UpdatedAt = SYSUTCDATETIME()
                      FROM dbo.ItemBranchInventory AS inventory
                      INNER JOIN dbo.Branches AS branch ON branch.BranchID = inventory.BranchID
                      WHERE inventory.ItemID = @item AND (@business IS NULL OR branch.BusinessID = @business);',
                    N'@item uniqueidentifier, @business uniqueidentifier, @cost decimal(19, 4)',
                    @item, @business, @cost;
            """,
            connection,
            transaction);
        command.Parameters.Add("@item", SqlDbType.UniqueIdentifier).Value = itemId;
        command.Parameters.Add("@business", SqlDbType.UniqueIdentifier).Value = (object?)businessId ?? DBNull.Value;
        var costParameter = command.Parameters.Add("@cost", SqlDbType.Decimal);
        costParameter.Precision = 19;
        costParameter.Scale = 4;
        costParameter.Value = cost;
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    private static async Task<CreateItemResponse?> FindByRequestAsync(SqlConnection connection, SqlTransaction transaction, Guid requestId, CancellationToken cancellationToken)
    {
        await using var command = new SqlCommand(
            "EXEC sp_executesql N'SELECT ItemID, ItemNumber, ItemName FROM dbo.Items WHERE CreateRequestID = @request;', N'@request uniqueidentifier', @request;",
            connection,
            transaction);
        command.Parameters.AddWithValue("@request", requestId);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken)
            ? new CreateItemResponse(reader.GetGuid(0), reader.GetString(1), reader.GetString(2), true)
            : null;
    }

    private static async Task<List<ItemAttributeKindView>> ReadKindsAsync(SqlConnection connection, SqlTransaction? transaction, bool activeOnly, CancellationToken cancellationToken)
    {
        var kinds = new List<KindRow>();
        await using (var command = new SqlCommand(
            "SELECT KindCode, DisplayName, ItemColumn, NameOrder, IsRequired, SortOrder FROM dbo.ItemAttributeKinds WHERE IsActive = 1 ORDER BY SortOrder;",
            connection,
            transaction))
        await using (var reader = await command.ExecuteReaderAsync(cancellationToken))
        {
            while (await reader.ReadAsync(cancellationToken))
            {
                kinds.Add(new KindRow(
                    reader.GetString(0),
                    reader.GetString(1),
                    reader.GetString(2),
                    reader.IsDBNull(3) ? null : reader.GetByte(3),
                    reader.GetBoolean(4),
                    reader.GetInt32(5)));
            }
        }

        var values = new Dictionary<string, List<ItemAttributeValueView>>(StringComparer.Ordinal);
        await using (var command = new SqlCommand(
            activeOnly
                ? "SELECT AttributeValueID, KindCode, Value, ValueEnglish, ExcludeFromName, SortOrder FROM dbo.ItemAttributeValues WHERE IsActive = 1 ORDER BY KindCode, SortOrder, Value;"
                : "SELECT AttributeValueID, KindCode, Value, ValueEnglish, ExcludeFromName, SortOrder FROM dbo.ItemAttributeValues ORDER BY KindCode, SortOrder, Value;",
            connection,
            transaction))
        await using (var reader = await command.ExecuteReaderAsync(cancellationToken))
        {
            while (await reader.ReadAsync(cancellationToken))
            {
                var kind = reader.GetString(1);
                if (!values.TryGetValue(kind, out var list))
                {
                    values[kind] = list = [];
                }

                list.Add(new ItemAttributeValueView(
                    reader.GetGuid(0),
                    reader.GetString(2),
                    reader.IsDBNull(3) ? null : reader.GetString(3),
                    reader.GetBoolean(4),
                    reader.GetInt32(5)));
            }
        }

        return kinds
            .Select(kind => new ItemAttributeKindView(
                kind.KindCode,
                kind.DisplayName,
                kind.NameOrder,
                kind.IsRequired,
                kind.SortOrder,
                values.TryGetValue(kind.KindCode, out var list) ? list : []))
            .ToList();
    }

    private static async Task<(ItemAttributeValueView View, string KindCode)?> ReadValueAsync(SqlConnection connection, SqlTransaction transaction, Guid valueId, CancellationToken cancellationToken)
    {
        await using var command = new SqlCommand(
            "SELECT AttributeValueID, KindCode, Value, ValueEnglish, ExcludeFromName, SortOrder FROM dbo.ItemAttributeValues WHERE AttributeValueID = @id;",
            connection,
            transaction);
        command.Parameters.AddWithValue("@id", valueId);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken))
        {
            return null;
        }

        return (new ItemAttributeValueView(
            reader.GetGuid(0),
            reader.GetString(2),
            reader.IsDBNull(3) ? null : reader.GetString(3),
            reader.GetBoolean(4),
            reader.GetInt32(5)), reader.GetString(1));
    }

    private static async Task AuthorizeAsync(
        SqlConnection connection,
        SqlTransaction transaction,
        CentralCaller caller,
        IReadOnlyList<string> permissionCodes,
        CancellationToken cancellationToken)
    {
        var names = permissionCodes.Select((_, index) => $"@code{index}").ToList();
        await using var command = new SqlCommand(
            $"""
            SELECT
                u.IsActive,
                b.IsActive,
                a.IsActive,
                CASE WHEN EXISTS (
                    SELECT 1
                    FROM dbo.UserRoles AS ur
                    INNER JOIN dbo.Roles AS r ON r.RoleID = ur.RoleID AND r.IsActive = 1
                    INNER JOIN dbo.RolePermissions AS rp ON rp.RoleID = r.RoleID
                    INNER JOIN dbo.Permissions AS p ON p.PermissionID = rp.PermissionID AND p.IsActive = 1
                    WHERE ur.UserID = u.UserID
                      AND p.PermissionCode IN (@admin, {string.Join(", ", names)})
                ) THEN 1 ELSE 0 END
            FROM dbo.Users AS u
            INNER JOIN dbo.UserBranchAccess AS a ON a.UserID = u.UserID AND a.BranchID = @branch
            INNER JOIN dbo.Branches AS b ON b.BranchID = a.BranchID
            WHERE u.UserID = @user;
            """,
            connection,
            transaction);
        command.Parameters.AddWithValue("@user", caller.UserId);
        command.Parameters.AddWithValue("@branch", caller.BranchId);
        command.Parameters.AddWithValue("@admin", PermissionCodes.SystemAdminister);
        for (var index = 0; index < permissionCodes.Count; index++)
        {
            command.Parameters.AddWithValue(names[index], permissionCodes[index]);
        }

        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken)
            || !reader.GetBoolean(0)
            || !reader.GetBoolean(1)
            || !reader.GetBoolean(2)
            || reader.GetInt32(3) != 1)
        {
            throw new ItemEditException(StatusCodes.Status403Forbidden, "ليست لديك صلاحية إضافة الأصناف في الإدارة المركزية.");
        }
    }

    private static async Task<ItemCatalogChange> LogAsync(
        SqlConnection connection,
        SqlTransaction transaction,
        string entityType,
        Guid entityId,
        string operation,
        string payload,
        Guid userId,
        CancellationToken cancellationToken)
    {
        await using var command = new SqlCommand(
            """
            IF OBJECT_ID(N'dbo.SyncChangeLog', N'U') IS NULL
                SELECT CAST(0 AS bigint);
            ELSE
                EXEC sp_executesql
                    N'INSERT INTO dbo.SyncChangeLog (EntityType, EntityId, Operation, Payload, ChangedByUserID)
                      OUTPUT inserted.ChangeSequence
                      VALUES (@entity, @id, @operation, @payload, @user);',
                    N'@entity nvarchar(64), @id uniqueidentifier, @operation nvarchar(16), @payload nvarchar(max), @user uniqueidentifier',
                    @entity, @id, @operation, @payload, @user;
            """,
            connection,
            transaction);
        command.Parameters.AddWithValue("@entity", entityType);
        command.Parameters.AddWithValue("@id", entityId);
        command.Parameters.AddWithValue("@operation", operation);
        command.Parameters.AddWithValue("@payload", payload);
        command.Parameters.AddWithValue("@user", userId);
        var sequence = (long)(await command.ExecuteScalarAsync(cancellationToken) ?? 0L);
        return new ItemCatalogChange(entityType, entityId, sequence, payload);
    }

    private static object Db(string? value) => value is null ? DBNull.Value : value;
}
