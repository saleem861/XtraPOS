using System.Data;
using Microsoft.Data.SqlClient;

namespace XtraPOS.Api.CentralHost;

/// <summary>
/// «ليش حاجز الأرقام؟» (المالك 21 ديسمبر 2026): رقم الجهاز التابع الملغى كان محجوزاً للأبد فيقفز الترقيم.
/// قبل اختيار رقم لجهاز جديد يُحرَّر رقم كل جهاز تابع لم تُسجَّل عليه أي عملية، إن كان ملغى الربط
/// أو رُبط ولم يدخل عليه أحد خلال 24 ساعة (إعداد لم يكتمل). الجهاز الذي عليه عمليات يبقى رقمه له فلا تختلط الحسابات.
/// سطر الجهاز يبقى للسجل برقم أرشيف فوق المليون.
/// </summary>
public static class PointNumberCleanup
{
    public const int ArchiveBase = 1_000_000;
    public const int AbandonedAfterHours = 24;

    /// <summary>كل ما يحمل عملاً للجهاز على المركز. محطة الجهاز التابع معرّفها معرّف الجهاز نفسه.</summary>
    public static readonly (string Table, string Column)[] History =
    [
        ("Sales", "DeviceID"), ("Sales", "POSStationID"),
        ("InventorySessions", "DeviceID"), ("InventorySessions", "StationID"),
        ("POSCashSessions", "DeviceID"), ("POSCashSessions", "POSStationID"),
        ("CashDrawerCounts", "DeviceID"), ("CashDrawerCounts", "POSStationID"),
        ("CashDrawerDecisions", "POSStationID"),
        ("CashExpenses", "DeviceID"), ("CashExpenses", "POSStationID"),
        ("CashBudgets", "DeviceID"), ("CashBudgets", "POSStationID"),
        ("CashTransfers", "FromDeviceID"), ("CashTransfers", "FromStationID"),
        ("CashTransfers", "ToStationID"), ("CashTransfers", "ReceivedDeviceID"),
        ("CashTransferEvents", "DeviceID"), ("CashTransferEvents", "StationID"),
        ("EmployeeCashErrors", "POSStationID"),
        ("PurchaseInvoices", "DeviceID"), ("PurchaseInvoices", "StationID"),
        ("SupplierPayments", "StationID"),
        ("BranchDebtCollections", "DeviceID"), ("BranchCollectionReversals", "DeviceID"),
        ("CreditAuditLog", "DeviceID"), ("CustomerFeedback", "StationID"),
        ("MembershipRoutingEvents", "StationID"),
    ];

    public static async Task<int> FreeUnusedAsync(SqlConnection central, SqlTransaction transaction, CancellationToken cancellationToken)
    {
        // LastLoginAt (الترحيل 074): قبله لا يُعرف هل دخل أحد، فلا يُحرَّر شيء.
        await using (var ready = new SqlCommand("SELECT CASE WHEN COL_LENGTH(N'dbo.CentralMobileDevices', N'LastLoginAt') IS NULL THEN 0 ELSE 1 END;", central, transaction))
        {
            if (Convert.ToInt32(await ready.ExecuteScalarAsync(cancellationToken)) == 0) return 0;
        }

        var unused = new List<string>();
        await using (var columns = new SqlCommand(
            "SELECT t.name, c.name FROM sys.columns AS c JOIN sys.tables AS t ON t.object_id = c.object_id WHERE t.schema_id = SCHEMA_ID(N'dbo');",
            central,
            transaction))
        {
            var existing = new HashSet<(string, string)>();
            await using var reader = await columns.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken)) existing.Add((reader.GetString(0), reader.GetString(1)));
            unused.AddRange(History.Where(existing.Contains).Select(item =>
                $"AND NOT EXISTS (SELECT 1 FROM dbo.{item.Table} WHERE {item.Column} = mobile.DeviceID)"));
            // تحويل بضاعة وُجّه لهذه النقطة: من يأخذ رقمها يستلمه.
            if (existing.Contains(("StockTransfers", "ToPosNumber")))
            {
                unused.Add("AND NOT EXISTS (SELECT 1 FROM dbo.StockTransfers WHERE ToPosNumber = mobile.PosNumber AND ToBranchID = mobile.BranchID)");
            }
        }

        await using var free = new SqlCommand(
            $"""
            DECLARE @freed TABLE (DeviceID uniqueidentifier PRIMARY KEY, BranchID uniqueidentifier, PosNumber int, ArchiveNumber int);
            DECLARE @last int = (SELECT ISNULL(MAX(PosNumber), @base) FROM dbo.CentralMobileDevices WITH (UPDLOCK, HOLDLOCK) WHERE PosNumber > @base);
            INSERT INTO @freed (DeviceID, BranchID, PosNumber, ArchiveNumber)
            SELECT mobile.DeviceID, mobile.BranchID, mobile.PosNumber, @last + ROW_NUMBER() OVER (ORDER BY mobile.PosNumber)
            FROM dbo.CentralMobileDevices AS mobile
            WHERE mobile.PosNumber < @base
              AND (mobile.IsActive = 0
                   OR (mobile.LastLoginAt IS NULL
                       AND mobile.RegisteredAt >= '20261217'
                       AND ISNULL(mobile.LastSeenAt, mobile.RegisteredAt) < DATEADD(HOUR, -@hours, SYSUTCDATETIME())))
              {string.Join("\n              ", unused)};

            IF EXISTS (SELECT 1 FROM @freed)
            BEGIN
                DELETE registry FROM dbo.CentralPosRegistry AS registry JOIN @freed AS freed ON freed.DeviceID = registry.DeviceID;
                UPDATE mobile SET IsActive = 0, PosNumber = freed.ArchiveNumber
                FROM dbo.CentralMobileDevices AS mobile JOIN @freed AS freed ON freed.DeviceID = mobile.DeviceID;
                IF OBJECT_ID(N'dbo.POSStations', N'U') IS NOT NULL
                    UPDATE station SET IsActive = 0, StationNumber = freed.ArchiveNumber
                    FROM dbo.POSStations AS station JOIN @freed AS freed ON freed.DeviceID = station.StationID;
                IF OBJECT_ID(N'dbo.Devices', N'U') IS NOT NULL
                    UPDATE device SET IsActive = 0
                    FROM dbo.Devices AS device JOIN @freed AS freed ON freed.DeviceID = device.DeviceID;
                IF OBJECT_ID(N'dbo.CentralPosDeviceSettings', N'U') IS NOT NULL
                    UPDATE settings SET PosNumber = NULL
                    FROM dbo.CentralPosDeviceSettings AS settings JOIN @freed AS freed ON freed.DeviceID = settings.DeviceID;
                -- النقطة الجديدة تبدأ بلا تحويل مال: لا ترث مفتاحي الجهاز القديم، إلا إن كان الرقم لنقطة أخرى قائمة.
                IF OBJECT_ID(N'dbo.CashTransferPoints', N'U') IS NOT NULL
                    DELETE point FROM dbo.CashTransferPoints AS point
                    JOIN @freed AS freed ON freed.BranchID = point.BranchID AND freed.PosNumber = point.PosNumber
                    WHERE NOT EXISTS (SELECT 1 FROM dbo.CentralPosRegistry WHERE PosNumber = point.PosNumber AND BranchID = point.BranchID)
                      AND NOT EXISTS (SELECT 1 FROM dbo.POSStations WHERE StationNumber = point.PosNumber AND BranchID = point.BranchID AND IsActive = 1);
            END;
            SELECT COUNT(*) FROM @freed;
            """,
            central,
            transaction);
        free.Parameters.Add("@base", SqlDbType.Int).Value = ArchiveBase;
        free.Parameters.Add("@hours", SqlDbType.Int).Value = AbandonedAfterHours;
        return Convert.ToInt32(await free.ExecuteScalarAsync(cancellationToken));
    }
}
