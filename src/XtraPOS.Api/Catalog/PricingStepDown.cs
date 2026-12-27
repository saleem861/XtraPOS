using Microsoft.Data.SqlClient;

namespace XtraPOS.Api.Catalog;

/// <summary>
/// «توجيه التحقق»: حين يرفض الزبون التحقق الإجباري يُسعَّر البيع بالمستوى الأدنى بدرجة واحدة دون إبلاغه
/// (قرار المالك 15 ديسمبر 2026): محل تجاري ← مستهلك كبير ← ذهبي ← فضي ← برونزي ← عادي، وزبون مميز ← عادي.
/// نسبة خصم الوزن تنزل كذلك إلى نسبة المستوى الأدنى، ولا تُطبَّق الأسعار الاستثنائية للزبون.
/// </summary>
public static class PricingStepDown
{
    private static readonly IReadOnlyDictionary<string, string> Lower = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
    {
        ["Dealer"] = "MajorCustomer",
        ["MajorCustomer"] = "Price1",
        ["Price1"] = "Price2",
        ["Price2"] = "Price3",
        ["Price3"] = PricingResolver.DefaultPriceCode,
        ["SpecialCustomer"] = PricingResolver.DefaultPriceCode,
    };

    private static readonly IReadOnlyDictionary<string, decimal> DefaultDiscounts = new Dictionary<string, decimal>(StringComparer.OrdinalIgnoreCase)
    {
        ["Dealer"] = 31.8182m,
        ["MajorCustomer"] = 26.2626m,
        ["Price1"] = 22m,
        ["Price2"] = 18m,
        ["Price3"] = 12m,
        ["SpecialCustomer"] = 10m,
        [PricingResolver.DefaultPriceCode] = 0m,
    };

    /// <summary>عدد درجات النزول: واحدة عند رفض التحقق، واثنتان عند «متابعة البيع» برقم واتساب غير مسجل.</summary>
    public static int Levels(int requested) => Math.Clamp(requested, 1, 2);

    /// <summary>«DealerPrice» و«MajorCustomerPrice» و«SpecialCustomerPrice» هي نفس المستوى.</summary>
    public static string Normalize(string? code)
    {
        var value = (code ?? "").Trim();
        if (value.Length > 5 && value.EndsWith("Price", StringComparison.OrdinalIgnoreCase)) value = value[..^5];
        return value.Length == 0 ? PricingResolver.DefaultPriceCode : value;
    }

    /// <summary>رمز المستوى الأدنى؛ المستوى غير المعروف ينزل إلى العادي.</summary>
    public static string LowerCode(string? code)
    {
        var normal = Normalize(code);
        if (string.Equals(normal, PricingResolver.DefaultPriceCode, StringComparison.OrdinalIgnoreCase)) return PricingResolver.DefaultPriceCode;
        return Lower.TryGetValue(normal, out var lower) ? lower : PricingResolver.DefaultPriceCode;
    }

    public static decimal DefaultDiscount(string code) =>
        DefaultDiscounts.TryGetValue(Normalize(code), out var discount) ? discount : 0m;

    /// <summary>نوع السعر للمستوى الأدنى (بالرمز أو برمزه المنتهي بـ Price)، أو null إن لم يوجد.</summary>
    public static async Task<(Guid PriceTypeId, string PriceCode)?> LowerTypeAsync(SqlConnection connection, string? currentCode, CancellationToken cancellationToken)
    {
        var lower = LowerCode(currentCode);
        await using var command = new SqlCommand(
            """
            SELECT TOP (1) PriceTypeID, PriceCode FROM dbo.PriceTypes
            WHERE IsActive = 1 AND (PriceCode = @code OR PriceCode = @code + N'Price')
            ORDER BY CASE WHEN PriceCode = @code THEN 0 ELSE 1 END;
            """,
            connection);
        command.Parameters.AddWithValue("@code", lower);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken)) return null;
        return (reader.GetGuid(0), reader.GetString(1));
    }

    /// <summary>
    /// نسبة خصم الوزن بعد النزول: نسبة التصنيف الذي سعره المستوى الأدنى (وإلا النسبة المعروفة لذلك المستوى)،
    /// ولا تزيد أبداً على نسبة الزبون الحالية.
    /// </summary>
    public static async Task<decimal> LowerDiscountAsync(SqlConnection connection, string? currentCode, decimal currentDiscount, CancellationToken cancellationToken)
    {
        var lower = LowerCode(currentCode);
        var discount = DefaultDiscount(lower);
        if (!string.Equals(lower, PricingResolver.DefaultPriceCode, StringComparison.OrdinalIgnoreCase))
        {
            await using var command = new SqlCommand(
                """
                SELECT TOP (1) classification.DefaultVariableValueDiscountPercent
                FROM dbo.CustomerClassifications AS classification
                INNER JOIN dbo.PriceTypes AS price ON price.PriceTypeID = classification.DefaultPriceTypeID
                WHERE classification.IsActive = 1 AND (price.PriceCode = @code OR price.PriceCode = @code + N'Price')
                ORDER BY classification.DefaultVariableValueDiscountPercent;
                """,
                connection);
            command.Parameters.AddWithValue("@code", lower);
            if (await command.ExecuteScalarAsync(cancellationToken) is decimal found) discount = found;
        }
        else
        {
            discount = 0m;
        }

        return Math.Min(Math.Max(0m, currentDiscount), discount);
    }
}
