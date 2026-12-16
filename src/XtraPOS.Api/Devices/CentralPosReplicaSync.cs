using System.Data;
using Microsoft.Data.SqlClient;
using XtraPOS.Api.Data;
using XtraPOS.Api.Setup;
using XtraPOS.Api.Sync;

namespace XtraPOS.Api.Devices;

public sealed class CentralPosReplicaSync(CentralConnectionFileStore centrals, SqlConnectionFactory branches, SyncStatusStore status, IHostEnvironment environment)
{
    public async Task<int> PullAsync(CancellationToken cancellationToken)
    {
        var settings = await centrals.ReadAsync(cancellationToken);
        if (settings is null || !await branches.DatabaseExistsAsync(cancellationToken))
        {
            status.Report("Standalone", "pos-replica", "لا يوجد اتصال محفوظ بالمركزية.", null);
            return 0;
        }

        try
        {
            var rows = new List<(int Number, Guid BranchId, string Name, string State)>();
            await using (var remote = new SqlConnection(settings.BuildConnectionString(settings.DatabaseName)))
            {
                await remote.OpenAsync(cancellationToken);
                if (!await TableExistsAsync(remote, "CentralPosRegistry", cancellationToken))
                {
                    return 0;
                }

                status.Report("InProgress", "pos-replica", null, null);
                await using var read = new SqlCommand("SELECT PosNumber, BranchID, PosName, Status FROM dbo.CentralPosRegistry;", remote);
                await using var reader = await read.ExecuteReaderAsync(cancellationToken);
                while (await reader.ReadAsync(cancellationToken))
                {
                    rows.Add((reader.GetInt32(0), reader.GetGuid(1), reader.GetString(2), reader.GetString(3)));
                }
            }

            await using var local = new SqlConnection(branches.CreateBranchConnectionString());
            await local.OpenAsync(cancellationToken);
            if (!await TableExistsAsync(local, "CentralPosReplica", cancellationToken))
            {
                return 0;
            }
            // «أجهزة الشركة»: المدير أعاد تسمية نقطة على المركز ← محطة هذا الفرع بنفس الرقم تأخذ الاسم الجديد،
            // فقط إن كان اسمها مطابقاً للاسم السابق في السجل (لا يُغيّر اسماً محلياً مختلفاً أصلاً).
            var previous = new Dictionary<int, string>();
            await using (var read = new SqlCommand("SELECT PosNumber, PosName FROM dbo.CentralPosReplica;", local))
            await using (var reader = await read.ExecuteReaderAsync(cancellationToken))
            {
                while (await reader.ReadAsync(cancellationToken))
                {
                    previous[reader.GetInt32(0)] = reader.GetString(1);
                }
            }

            foreach (var row in rows)
            {
                if (previous.TryGetValue(row.Number, out var oldName) && !string.Equals(oldName, row.Name, StringComparison.Ordinal))
                {
                    await RenameStationAsync(local, row.Number, row.BranchId, oldName, row.Name, cancellationToken);
                }

                await using var merge = new SqlCommand(
                    """
                    MERGE dbo.CentralPosReplica AS target
                    USING (SELECT @number AS PosNumber) AS source
                    ON target.PosNumber = source.PosNumber
                    WHEN MATCHED THEN UPDATE SET BranchID = @branch, PosName = @name, Status = @status, SyncedAtUtc = SYSUTCDATETIME()
                    WHEN NOT MATCHED THEN INSERT (PosNumber, BranchID, PosName, Status) VALUES (@number, @branch, @name, @status);
                    """,
                    local);
                merge.Parameters.Add("@number", SqlDbType.Int).Value = row.Number;
                merge.Parameters.Add("@branch", SqlDbType.UniqueIdentifier).Value = row.BranchId;
                merge.Parameters.Add("@name", SqlDbType.NVarChar, 200).Value = row.Name;
                merge.Parameters.Add("@status", SqlDbType.NVarChar, 20).Value = row.State;
                await merge.ExecuteNonQueryAsync(cancellationToken);
            }

            await RemoveMissingAsync(local, rows.Select(row => row.Number).Distinct().ToArray(), cancellationToken);
            status.Report("Success", "pos-replica", null, null);
            return rows.Count;
        }
        catch (Exception exception)
        {
            var id = SetupLog.Fail(environment.ContentRootPath, environment.EnvironmentName, "pos-replica", exception);
            var detail = SqlEndpointSettings.DescribeConnectionFailure(exception);
            status.Report("Error", "pos-replica", detail, id);
            return 0;
        }
    }

    public static async Task RenameStationAsync(SqlConnection local, int number, Guid branchId, string oldName, string newName, CancellationToken cancellationToken)
    {
        if (newName.Length > 100 || !await TableExistsAsync(local, "POSStations", cancellationToken))
        {
            return;
        }

        await using var rename = new SqlCommand(
            """
            UPDATE dbo.POSStations SET StationName = @new
            WHERE StationNumber = @number AND BranchID = @branch AND StationName = @old;
            """,
            local);
        rename.Parameters.Add("@new", SqlDbType.NVarChar, 100).Value = newName;
        rename.Parameters.Add("@old", SqlDbType.NVarChar, 200).Value = oldName;
        rename.Parameters.Add("@number", SqlDbType.Int).Value = number;
        rename.Parameters.Add("@branch", SqlDbType.UniqueIdentifier).Value = branchId;
        await rename.ExecuteNonQueryAsync(cancellationToken);
    }

    private static async Task RemoveMissingAsync(SqlConnection connection, int[] numbers, CancellationToken cancellationToken)
    {
        if (numbers.Length == 0)
        {
            await using var clear = new SqlCommand("DELETE FROM dbo.CentralPosReplica;", connection);
            await clear.ExecuteNonQueryAsync(cancellationToken);
            return;
        }

        var names = new string[numbers.Length];
        await using var remove = new SqlCommand { Connection = connection };
        for (var index = 0; index < numbers.Length; index++)
        {
            names[index] = "@n" + index.ToString(System.Globalization.CultureInfo.InvariantCulture);
            remove.Parameters.Add(names[index], SqlDbType.Int).Value = numbers[index];
        }

        remove.CommandText = "DELETE FROM dbo.CentralPosReplica WHERE PosNumber NOT IN (" + string.Join(", ", names) + ");";
        await remove.ExecuteNonQueryAsync(cancellationToken);
    }

    private static async Task<bool> TableExistsAsync(SqlConnection connection, string tableName, CancellationToken cancellationToken)
    {
        await using var command = new SqlCommand("SELECT CASE WHEN OBJECT_ID(@name, N'U') IS NULL THEN 0 ELSE 1 END;", connection);
        command.Parameters.Add("@name", SqlDbType.NVarChar, 128).Value = "dbo." + tableName;
        var found = await command.ExecuteScalarAsync(cancellationToken);
        return found is not null && found is not DBNull && Convert.ToInt32(found) == 1;
    }
}
