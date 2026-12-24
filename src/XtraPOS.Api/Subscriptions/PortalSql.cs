using Microsoft.Data.SqlClient;

namespace XtraPOS.Api.Subscriptions;

/// <summary>أوامر SQL قصيرة لبوابة الاشتراكات. القيم دائماً معاملات (parameters)، لا نص داخل الأمر.</summary>
internal static class PortalSql
{
    public static SqlCommand Command(SqlConnection connection, SqlTransaction? transaction, string sql, params (string Name, object? Value)[] values)
    {
        var command = new SqlCommand(sql, connection, transaction);
        foreach (var (name, value) in values)
        {
            if (value is byte[] bytes) command.Parameters.Add("@" + name, System.Data.SqlDbType.VarBinary, -1).Value = bytes;
            else if (value is DateOnly date) command.Parameters.Add("@" + name, System.Data.SqlDbType.Date).Value = date.ToDateTime(TimeOnly.MinValue);
            else if (value is DateTime time) command.Parameters.Add("@" + name, System.Data.SqlDbType.DateTime2).Value = time;
            else command.Parameters.AddWithValue("@" + name, value ?? DBNull.Value);
        }

        return command;
    }

    public static async Task<int> ExecuteAsync(SqlConnection connection, SqlTransaction? transaction, string sql, CancellationToken cancellationToken, params (string Name, object? Value)[] values)
    {
        await using var command = Command(connection, transaction, sql, values);
        return await command.ExecuteNonQueryAsync(cancellationToken);
    }

    public static async Task<T?> ScalarAsync<T>(SqlConnection connection, SqlTransaction? transaction, string sql, CancellationToken cancellationToken, params (string Name, object? Value)[] values)
    {
        await using var command = Command(connection, transaction, sql, values);
        var value = await command.ExecuteScalarAsync(cancellationToken);
        return value is null or DBNull ? default : (T)value;
    }

    public static async Task<List<T>> QueryAsync<T>(SqlConnection connection, SqlTransaction? transaction, string sql, Func<SqlDataReader, T> map, CancellationToken cancellationToken, params (string Name, object? Value)[] values)
    {
        await using var command = Command(connection, transaction, sql, values);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        var rows = new List<T>();
        while (await reader.ReadAsync(cancellationToken)) rows.Add(map(reader));
        return rows;
    }

    public static async Task<T?> FirstAsync<T>(SqlConnection connection, SqlTransaction? transaction, string sql, Func<SqlDataReader, T> map, CancellationToken cancellationToken, params (string Name, object? Value)[] values)
        where T : class =>
        (await QueryAsync(connection, transaction, sql, map, cancellationToken, values)).FirstOrDefault();

    /// <summary>قفل باسم داخل المعاملة: يمنع طلبين متزامنين من تجاوز الحد نفسه.</summary>
    public static Task LockAsync(SqlConnection connection, SqlTransaction transaction, string resource, CancellationToken cancellationToken) =>
        ExecuteAsync(connection, transaction,
            """
            DECLARE @result int;
            EXEC @result = sp_getapplock @Resource = @resource, @LockMode = N'Exclusive', @LockOwner = N'Transaction', @LockTimeout = 10000;
            IF @result < 0 THROW 51001, N'Lock timeout.', 1;
            """,
            cancellationToken, ("resource", resource));

    public static bool IsDuplicate(SqlException exception) => exception.Number is 2601 or 2627;

    /// <summary>
    /// يعيد العمل إن اختاره SQL Server ضحية تشابك أقفال (1205): معاملته أُلغيت كاملة، فلا أثر لها.
    /// للأعمال الآمنة للتكرار فقط.
    /// </summary>
    public static async Task<T> RetryDeadlockAsync<T>(Func<Task<T>> work, CancellationToken cancellationToken)
    {
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                return await work();
            }
            catch (SqlException exception) when (exception.Number == 1205 && attempt < 5)
            {
                await Task.Delay(Random.Shared.Next(20, 80) * attempt, cancellationToken);
            }
        }
    }

    public static string? Text(this SqlDataReader reader, int index) => reader.IsDBNull(index) ? null : reader.GetString(index);
    public static Guid? Id(this SqlDataReader reader, int index) => reader.IsDBNull(index) ? null : reader.GetGuid(index);
    public static DateTime Time(this SqlDataReader reader, int index) => DateTime.SpecifyKind(reader.GetDateTime(index), DateTimeKind.Utc);
    public static DateTime? TimeOrNull(this SqlDataReader reader, int index) => reader.IsDBNull(index) ? null : reader.Time(index);
    public static DateOnly? Day(this SqlDataReader reader, int index) => reader.IsDBNull(index) ? null : DateOnly.FromDateTime(reader.GetDateTime(index));

    public static string? Clip(string? value, int max)
    {
        var text = value?.Trim();
        return string.IsNullOrEmpty(text) ? null : text.Length > max ? text[..max] : text;
    }
}
