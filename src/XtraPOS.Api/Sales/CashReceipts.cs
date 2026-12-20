using System.Collections.Concurrent;
using Microsoft.Data.SqlClient;

namespace XtraPOS.Api.Sales;

/// <summary>
/// «نقد ووصولات» (قرار المالك 20 ديسمبر 2026): كل تحويل مال وكل ميزانية يحمل جزء الوصولات من مبلغه
/// (وصولات الفيزا أو أي ورقة عليها مبلغ). Amount = المجموع، ReceiptsAmount = الوصولات، والنقد = الفرق.
/// كل جرار له رصيدان متوقعان: نقد ووصولات (خانة «بطاقات ووصولات» في العد)، فيُعرف النقد الحقيقي في الخزنة (جرار المخزن).
/// </summary>
public static class CashReceipts
{
    public const string Label = "بطاقات ووصولات";

    private static readonly ConcurrentDictionary<string, bool> Columns = new(StringComparer.Ordinal);

    /// <summary>
    /// خانتا النقد والوصولات، كل واحدة مكررة للتأكد. الوصولات اختيارية (فارغة = صفر)، والمجموع أكبر من صفر.
    /// null عند الصحة، وإلا نص الخطأ بالعربية.
    /// </summary>
    public static string? CheckSplit(decimal? cash, decimal? confirmCash, decimal? receipts, decimal? confirmReceipts, decimal maxTotal)
    {
        var cashValue = cash ?? 0m;
        var receiptsValue = receipts ?? 0m;
        if ((cash ?? 0m) != (confirmCash ?? 0m))
        {
            return "مبلغ النقد الأول لا يطابق الثاني. تحقق وأعد الإدخال.";
        }

        if ((receipts ?? 0m) != (confirmReceipts ?? 0m))
        {
            return "مبلغ الوصولات الأول لا يطابق الثاني. تحقق وأعد الإدخال.";
        }

        if (cashValue < 0m || receiptsValue < 0m)
        {
            return "المبلغ لا يكون أقل من صفر.";
        }

        if (cashValue + receiptsValue <= 0m)
        {
            return "أدخل مبلغ النقد أو الوصولات.";
        }

        if (cashValue + receiptsValue > maxTotal)
        {
            return "المبلغ أكبر من المسموح في حركة واحدة.";
        }

        if (decimal.Round(cashValue, 2, MidpointRounding.AwayFromZero) != cashValue
            || decimal.Round(receiptsValue, 2, MidpointRounding.AwayFromZero) != receiptsValue)
        {
            return "المبلغ بخانتين عشريتين على الأكثر.";
        }

        return null;
    }

    /// <summary>جزء النقد من مجموع فيه وصولات.</summary>
    public static decimal Cash(decimal total, decimal receipts) => total - receipts;

    /// <summary>هل في الجدول عمود ReceiptsAmount (الترحيل 086 فرع / 089 مركز)؟ تُحفظ الإجابة «نعم» فقط، فلا يُسأل كل مرة.</summary>
    public static async Task<bool> HasColumnAsync(SqlConnection connection, string table, CancellationToken cancellationToken)
    {
        var key = connection.DataSource + "|" + connection.Database + "|" + table;
        if (Columns.TryGetValue(key, out var known))
        {
            return known;
        }

        await using var command = new SqlCommand("SELECT COL_LENGTH(@table, N'ReceiptsAmount');", connection);
        command.Parameters.AddWithValue("@table", "dbo." + table);
        var exists = await command.ExecuteScalarAsync(cancellationToken) is not null and not DBNull;
        if (exists)
        {
            Columns[key] = true;
        }

        return exists;
    }

    /// <summary>تعبير SELECT لعمود الوصولات: العمود نفسه، أو صفر على قاعدة لم تُحدَّث بعد.</summary>
    public static async Task<string> SelectAsync(SqlConnection connection, string table, CancellationToken cancellationToken) =>
        await HasColumnAsync(connection, table, cancellationToken) ? "ReceiptsAmount" : "CAST(0 AS decimal(19, 4)) AS ReceiptsAmount";
}
