using System.Data;
using Microsoft.Data.SqlClient;

namespace XtraPOS.Api.Setup;

/// <summary>
/// «فرع تابع» بقاعدة بيانات خاصة (طلب المالك 14 ديسمبر 2026): حاسوب مبيعات وفوترة يُسجَّل كنقطة بيع جديدة
/// (كاونتر جديد) لفرع موجود، بقاعدته المحلية المربوطة بالمركز. حاسوب الفرع الرئيسي يبقى صاحب جرد الفرع:
/// - الكاونتر لا يأخذ طلبات تصحيح الكمية ولا التحويلات ولا الجرد المخصص للفرع (يأخذها حاسوب الفرع وحده).
/// - كل حركة مخزون على الكاونتر (بيع، مرتجع، شراء...) تُثبَّت على رصيد المركز فوراً كطلب تصحيح بالفارق،
///   فيأخذ حاسوب الفرع الفارق في أول مزامنة (كما في بيع النقطة التابعة على المركز).
/// العلامة في SystemSettings: CounterDatabase = رقم النقطة.
/// </summary>
public static class CounterDatabase
{
    public const string SettingKey = "CounterDatabase";

    /// <summary>رقم نقطة الكاونتر، أو null لقاعدة فرع عادية.</summary>
    public static async Task<int?> PosNumberAsync(SqlConnection local, CancellationToken cancellationToken)
    {
        await using var command = new SqlCommand(
            """
            IF OBJECT_ID(N'dbo.SystemSettings', N'U') IS NOT NULL
                SELECT SettingValue FROM dbo.SystemSettings WHERE SettingKey = @key;
            """,
            local);
        command.Parameters.Add("@key", SqlDbType.NVarChar, 100).Value = SettingKey;
        var value = await command.ExecuteScalarAsync(cancellationToken) as string;
        return Parse(value);
    }

    public static int? Parse(string? value) =>
        int.TryParse(value?.Trim(), System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var number) && number > 0
            ? number
            : null;

    public static async Task MarkAsync(SqlConnection local, int posNumber, CancellationToken cancellationToken)
    {
        await using var command = new SqlCommand(
            """
            IF EXISTS (SELECT 1 FROM dbo.SystemSettings WHERE SettingKey = @key)
                UPDATE dbo.SystemSettings SET SettingValue = @value WHERE SettingKey = @key;
            ELSE
                INSERT INTO dbo.SystemSettings (SettingKey, SettingValue) VALUES (@key, @value);
            """,
            local);
        command.Parameters.Add("@key", SqlDbType.NVarChar, 100).Value = SettingKey;
        command.Parameters.Add("@value", SqlDbType.NVarChar, 100).Value = posNumber.ToString(System.Globalization.CultureInfo.InvariantCulture);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    /// <summary>سبب طلب التصحيح الذي يراه حاسوب الفرع.</summary>
    public static string Reason(int posNumber, string sourceLabel) =>
        $"{sourceLabel} من الكاونتر {posNumber} (قاعدة خاصة)";
}
