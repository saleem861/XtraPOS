using System.Data;
using Microsoft.Data.SqlClient;

namespace XtraPOS.Api.Catalog;

/// <summary>
/// قرار المالك (9 ديسمبر 2026): أسماء الفروع في كل القوائم غير مكررة. عند تكرار الاسم (فروع قديمة مكررة
/// على المركز) يبقى فرع الجهاز، وإلا الفرع الذي أرسل أرصدته للمركز مؤخراً، وإلا الأحدث إنشاءً.
/// </summary>
public static class BranchDirectory
{
    public static async Task<IReadOnlyList<(Guid BranchId, string BranchName)>> ReadDistinctAsync(
        SqlConnection connection,
        SqlTransaction? transaction,
        Guid currentBranchId,
        Guid? businessId,
        CancellationToken cancellationToken)
    {
        var branches = new List<(Guid, string)>();
        await using var command = new SqlCommand(
            """
            DECLARE @scope uniqueidentifier = COALESCE(@business, (SELECT BusinessID FROM dbo.Branches WHERE BranchID = @current));
            DECLARE @activity nvarchar(400) = CASE WHEN OBJECT_ID(N'dbo.BranchSnapshotStatus', N'U') IS NOT NULL
                THEN N'LEFT JOIN dbo.BranchSnapshotStatus AS status ON status.BranchID = branch.BranchID'
                ELSE N'' END;
            DECLARE @order nvarchar(400) = CASE WHEN OBJECT_ID(N'dbo.BranchSnapshotStatus', N'U') IS NOT NULL
                THEN N'CASE WHEN status.LastPushAt IS NULL THEN 1 ELSE 0 END, status.LastPushAt DESC, '
                ELSE N'' END;
            DECLARE @sql nvarchar(max) = N'
                WITH ranked AS
                (
                    SELECT branch.BranchID, LTRIM(RTRIM(branch.BranchName)) AS BranchName,
                           ROW_NUMBER() OVER (
                               PARTITION BY LTRIM(RTRIM(branch.BranchName))
                               ORDER BY CASE WHEN branch.BranchID = @current THEN 0 ELSE 1 END, ' + @order + N'branch.CreatedAt DESC) AS Position
                    FROM dbo.Branches AS branch
                    ' + @activity + N'
                    WHERE branch.BranchID = @current OR (branch.IsActive = 1 AND branch.BusinessID = @scope)
                )
                SELECT BranchID, BranchName FROM ranked
                WHERE Position = 1
                ORDER BY CASE WHEN BranchID = @current THEN 0 ELSE 1 END, BranchName;';
            EXEC sys.sp_executesql @sql, N'@current uniqueidentifier, @scope uniqueidentifier', @current, @scope;
            """,
            connection,
            transaction);
        command.Parameters.Add("@current", SqlDbType.UniqueIdentifier).Value = currentBranchId;
        command.Parameters.Add("@business", SqlDbType.UniqueIdentifier).Value = (object?)businessId ?? DBNull.Value;
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            branches.Add((reader.GetGuid(0), reader.GetString(1)));
        }

        return branches;
    }
}
