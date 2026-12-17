using System.Data;
using Microsoft.Data.SqlClient;
using XtraPOS.Api.Security;

namespace XtraPOS.Api.Inventory;

/// <summary>
/// «تحديد المواقع» (المالك، 17 ديسمبر 2026): موقع كل فرع (والمخزن) على الخريطة، يُحفظ في المركز على dbo.Branches.
/// شاشة الجرد تقارن موقع الجهاز بهذه المواقع وتحذّر من يجرد فرعاً وهو موجود في فرع آخر.
/// </summary>
public sealed class BranchLocationService(InventoryCountService inventory, ILogger<BranchLocationService> logger)
{
    public const string CentralRequired = "حفظ موقع الفرع يحتاج الاتصال بالمركز، والمركز غير متاح الآن.";
    public const string MigrationMissing = "قاعدة المركز لم تُحدَّث بعد لمواقع الفروع (الترحيل 077).";

    public async Task<object> ListAsync(PosDeviceContext device, CancellationToken cancellationToken)
    {
        var rows = new List<object>();
        var central = await inventory.OpenCentralAsync(cancellationToken);
        if (central is null) return new { branches = rows, notice = CentralRequired };
        await using var lease = central;
        if (!await HasColumnsAsync(central, cancellationToken)) return new { branches = rows, notice = MigrationMissing };
        try
        {
            await using var command = new SqlCommand(
                """
                SELECT BranchID, BranchName, ISNULL(BranchType, N''), Latitude, Longitude, LocationSetAt, LocationSetBy
                FROM dbo.Branches
                WHERE BusinessID = @business AND IsActive = 1
                ORDER BY CASE WHEN BranchID = @current THEN 0 ELSE 1 END, BranchName;
                """,
                central);
            command.Parameters.Add("@business", SqlDbType.UniqueIdentifier).Value = device.BusinessId;
            command.Parameters.Add("@current", SqlDbType.UniqueIdentifier).Value = device.BranchId;
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                var id = reader.GetGuid(0);
                rows.Add(new
                {
                    branchId = id,
                    branchName = reader.GetString(1),
                    warehouse = string.Equals(reader.GetString(2), "Warehouse", StringComparison.OrdinalIgnoreCase),
                    current = id == device.BranchId,
                    latitude = reader.IsDBNull(3) ? (decimal?)null : reader.GetDecimal(3),
                    longitude = reader.IsDBNull(4) ? (decimal?)null : reader.GetDecimal(4),
                    setAt = reader.IsDBNull(5) ? (DateTime?)null : DateTime.SpecifyKind(reader.GetDateTime(5), DateTimeKind.Utc),
                    setBy = reader.IsDBNull(6) ? null : reader.GetString(6),
                });
            }
        }
        catch (SqlException exception)
        {
            logger.LogWarning(exception, "Branch locations were not read from central.");
            return new { branches = new List<object>(), notice = "تعذر قراءة مواقع الفروع من المركز." };
        }

        return new { branches = rows, notice = (string?)null };
    }

    public async Task<object> SaveAsync(PosDeviceContext device, Guid branchId, decimal? latitude, decimal? longitude, CancellationToken cancellationToken)
    {
        var clear = latitude is null && longitude is null;
        if (!clear)
        {
            if (latitude is not decimal lat || longitude is not decimal lng || lat < -90 || lat > 90 || lng < -180 || lng > 180)
            {
                throw new InventoryException("الموقع غير صالح.", StatusCodes.Status400BadRequest);
            }
        }

        var central = await inventory.OpenCentralAsync(cancellationToken)
            ?? throw new InventoryException(CentralRequired, StatusCodes.Status503ServiceUnavailable);
        await using var lease = central;
        if (!await HasColumnsAsync(central, cancellationToken))
        {
            throw new InventoryException(MigrationMissing, StatusCodes.Status503ServiceUnavailable);
        }

        await using var command = new SqlCommand(
            """
            UPDATE dbo.Branches
            SET Latitude = @lat, Longitude = @lng,
                LocationSetAt = CASE WHEN @lat IS NULL THEN NULL ELSE SYSUTCDATETIME() END,
                LocationSetBy = CASE WHEN @lat IS NULL THEN NULL ELSE @by END
            WHERE BranchID = @branch AND BusinessID = @business AND IsActive = 1;
            """,
            central);
        command.Parameters.Add("@lat", SqlDbType.Decimal).Value = clear ? DBNull.Value : Math.Round(latitude!.Value, 6);
        command.Parameters["@lat"].Precision = 9;
        command.Parameters["@lat"].Scale = 6;
        command.Parameters.Add("@lng", SqlDbType.Decimal).Value = clear ? DBNull.Value : Math.Round(longitude!.Value, 6);
        command.Parameters["@lng"].Precision = 9;
        command.Parameters["@lng"].Scale = 6;
        command.Parameters.Add("@by", SqlDbType.NVarChar, 200).Value = device.DisplayName;
        command.Parameters.Add("@branch", SqlDbType.UniqueIdentifier).Value = branchId;
        command.Parameters.Add("@business", SqlDbType.UniqueIdentifier).Value = device.BusinessId;
        var changed = await command.ExecuteNonQueryAsync(cancellationToken);
        if (changed == 0) throw new InventoryException("الفرع غير موجود.", StatusCodes.Status404NotFound);
        logger.LogInformation("Branch {BranchId} location {Action} by {User}.", branchId, clear ? "cleared" : "saved", device.UserId);
        return new { saved = true };
    }

    private static async Task<bool> HasColumnsAsync(SqlConnection central, CancellationToken cancellationToken)
    {
        await using var check = new SqlCommand(
            "SELECT CASE WHEN COL_LENGTH(N'dbo.Branches', N'Latitude') IS NULL OR COL_LENGTH(N'dbo.Branches', N'LocationSetBy') IS NULL THEN 0 ELSE 1 END;",
            central);
        return Convert.ToInt32(await check.ExecuteScalarAsync(cancellationToken)) == 1;
    }
}
