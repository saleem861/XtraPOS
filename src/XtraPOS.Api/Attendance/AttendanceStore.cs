using System.Data;
using Microsoft.Data.SqlClient;
using XtraPOS.Api.Membership;

namespace XtraPOS.Api.Attendance;

public class AttendanceException(string message, int statusCode = StatusCodes.Status400BadRequest, object? details = null) : Exception(message)
{
    public int StatusCode { get; } = statusCode;
    /// <summary>معلومات للشاشة (مثل الدوام السابق المفتوح).</summary>
    public object? Details { get; } = details;
}

/// <summary>قراءة جداول الدوام وكتابتها على اتصال مفتوح بالمركز.</summary>
internal static class AttendanceStore
{
    public static TimeZoneInfo Zone => MembershipCalendar.Zone;

    public static SqlCommand Command(SqlConnection connection, SqlTransaction? transaction, string sql, params (string Name, object? Value)[] values)
    {
        var command = new SqlCommand(sql, connection, transaction);
        foreach (var (name, value) in values)
        {
            switch (value)
            {
                case Guid id: command.Parameters.Add(name, SqlDbType.UniqueIdentifier).Value = id; break;
                case DateOnly day: command.Parameters.Add(name, SqlDbType.Date).Value = day.ToDateTime(TimeOnly.MinValue); break;
                case DateTime time: command.Parameters.Add(name, SqlDbType.DateTime2).Value = time; break;
                case bool flag: command.Parameters.Add(name, SqlDbType.Bit).Value = flag; break;
                case int number: command.Parameters.Add(name, SqlDbType.Int).Value = number; break;
                case string text: command.Parameters.Add(name, SqlDbType.NVarChar, -1).Value = text; break;
                case decimal amount: command.Parameters.AddWithValue(name, amount); break;
                case byte[] bytes: command.Parameters.Add(name, SqlDbType.VarBinary, -1).Value = bytes; break;
                case null: command.Parameters.AddWithValue(name, DBNull.Value); break;
                default: throw new ArgumentException($"Unsupported parameter {name}.");
            }
        }

        return command;
    }

    /// <summary>قيمة قد تكون null في عمود معرّف أو وقت: النوع معروف من الاسم فلا يخلط SQL الأنواع.</summary>
    public static SqlCommand With(this SqlCommand command, string name, SqlDbType type, object? value)
    {
        command.Parameters.Add(name, type).Value = value ?? DBNull.Value;
        return command;
    }

    public static async Task<List<T>> ListAsync<T>(SqlCommand command, Func<SqlDataReader, T> map, CancellationToken cancellationToken)
    {
        await using (command)
        {
            var rows = new List<T>();
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken)) rows.Add(map(reader));
            return rows;
        }
    }

    public static async Task<int> RunAsync(SqlCommand command, CancellationToken cancellationToken)
    {
        await using (command) return await command.ExecuteNonQueryAsync(cancellationToken);
    }

    public static DateTime Utc(SqlDataReader reader, int index) => DateTime.SpecifyKind(reader.GetDateTime(index), DateTimeKind.Utc);
    public static DateTime? UtcOrNull(SqlDataReader reader, int index) => reader.IsDBNull(index) ? null : Utc(reader, index);
    public static string? Text(SqlDataReader reader, int index) => reader.IsDBNull(index) ? null : reader.GetString(index);

    public static async Task<DateTime> NowAsync(SqlConnection central, SqlTransaction? transaction, CancellationToken cancellationToken)
    {
        await using var command = new SqlCommand("SELECT CAST(SYSUTCDATETIME() AS datetime2(0));", central, transaction);
        return DateTime.SpecifyKind((DateTime)(await command.ExecuteScalarAsync(cancellationToken))!, DateTimeKind.Utc);
    }

    public static async Task<List<AttendancePeriod>> PeriodsAsync(
        SqlConnection central, SqlTransaction? transaction, string where, DateTime now, ShiftRules shifts, CancellationToken cancellationToken, params (string Name, object? Value)[] values)
    {
        var today = AttendanceRules.LocalDay(now, Zone);
        var rows = await ListAsync(
            Command(central, transaction,
                $"""
                 SELECT period.AttendanceID, period.EmployeeID, period.EmployeeName, period.BranchID, period.BranchName, period.WorkDate, period.InAt, period.OutAt,
                        period.InSource, period.OutSource, period.OriginalIn, period.OriginalOut, period.ConfirmedOpenAt, period.NeedsReview, rest.Seconds, rest.OpenAt
                 FROM dbo.StaffAttendance AS period
                 OUTER APPLY (SELECT SUM(CASE WHEN pause.EndAt IS NULL THEN 0 ELSE DATEDIFF(SECOND, pause.StartAt, pause.EndAt) END) AS Seconds, MAX(CASE WHEN pause.EndAt IS NULL THEN pause.StartAt END) AS OpenAt
                              FROM dbo.StaffAttendanceBreaks AS pause WHERE pause.AttendanceID = period.AttendanceID) AS rest
                 WHERE period.Voided = 0 AND {where}
                 ORDER BY period.InAt DESC;
                 """, values),
            reader => new AttendancePeriod
            {
                Id = reader.GetGuid(0),
                EmployeeId = reader.GetGuid(1),
                EmployeeName = reader.GetString(2),
                BranchId = reader.GetGuid(3),
                BranchName = reader.GetString(4),
                WorkDate = DateOnly.FromDateTime(reader.GetDateTime(5)),
                InAt = Utc(reader, 6),
                OutAt = UtcOrNull(reader, 7),
                InSource = reader.GetString(8),
                OutSource = Text(reader, 9),
                OriginalIn = UtcOrNull(reader, 10),
                OriginalOut = UtcOrNull(reader, 11),
                ConfirmedOpenAt = UtcOrNull(reader, 12),
                NeedsReview = reader.GetBoolean(13),
                BreakMinutes = reader.IsDBNull(14) ? 0 : reader.GetInt32(14) / 60,
                BreakSince = UtcOrNull(reader, 15),
            },
            cancellationToken);
        return rows.Select(period => AttendanceRules.Evaluate(period, now, today, shifts)).ToList();
    }

    public sealed record Request(
        Guid Id, Guid EmployeeId, string EmployeeName, Guid BranchId, string BranchName, Guid? AttendanceId, string Kind, DateOnly WorkDate,
        DateTime? OldIn, DateTime? OldOut, DateTime? NewIn, DateTime? NewOut, string? Reason, string Status, DateTime CreatedAt,
        DateTime? DecidedAt, string? DecidedByName, string? DecisionNote, DateTime? SeenAt, bool HasEvidence = false, Guid? FirstApprovedById = null, string? FirstApprovedByName = null);

    public static Task<List<Request>> RequestsAsync(
        SqlConnection central, SqlTransaction? transaction, string where, CancellationToken cancellationToken, params (string Name, object? Value)[] values) =>
        ListAsync(
            Command(central, transaction,
                $"""
                 SELECT request.RequestID, request.EmployeeID, request.EmployeeName, request.BranchID, request.BranchName, request.AttendanceID, request.Kind, request.WorkDate,
                        request.OldIn, request.OldOut, request.NewIn, request.NewOut, request.Reason, request.Status, request.CreatedAt,
                        request.DecidedAt, request.DecidedByName, request.DecisionNote, request.SeenAt,
                        CASE WHEN request.EvidenceType IS NULL THEN 0 ELSE 1 END, request.FirstApprovedByID, request.FirstApprovedByName
                 FROM dbo.StaffAttendanceRequests AS request
                 WHERE {where}
                 ORDER BY request.CreatedAt DESC;
                 """, values),
            reader => new Request(
                reader.GetGuid(0), reader.GetGuid(1), reader.GetString(2), reader.GetGuid(3), reader.GetString(4),
                reader.IsDBNull(5) ? null : reader.GetGuid(5), reader.GetString(6), DateOnly.FromDateTime(reader.GetDateTime(7)),
                UtcOrNull(reader, 8), UtcOrNull(reader, 9), UtcOrNull(reader, 10), UtcOrNull(reader, 11), Text(reader, 12), reader.GetString(13), Utc(reader, 14),
                UtcOrNull(reader, 15), Text(reader, 16), Text(reader, 17), UtcOrNull(reader, 18), reader.GetInt32(19) == 1, reader.IsDBNull(20) ? null : reader.GetGuid(20), Text(reader, 21)),
            cancellationToken);

    public static async Task<AttendanceSettings> LoadSettingsAsync(SqlConnection central, SqlTransaction? transaction, Guid business, CancellationToken cancellationToken)
    {
        await using var command = Command(central, transaction,
            "SELECT Settings FROM dbo.StaffAttendanceSettings WHERE BusinessID = @business AND ScopeType = N'General' AND ScopeID = @business;", ("@business", business));
        return AttendanceSettings.Parse(await command.ExecuteScalarAsync(cancellationToken) as string);
    }

    /// <summary>إعدادات هذا الموظف في هذا الفرع اليوم: المخصص له ثم مجموعته ثم الفرع ثم العامة.</summary>
    public static async Task<AttendanceSettings> LoadSettingsAsync(SqlConnection central, SqlTransaction? transaction, Guid business, Guid employee, Guid branch, CancellationToken cancellationToken)
    {
        var today = AttendanceRules.LocalDay(await NowAsync(central, transaction, cancellationToken), Zone);
        return (await LoadPolicyAsync(central, transaction, business, cancellationToken)).On(today, employee, branch);
    }

    /// <summary>كل ما حُفظ من إعدادات مع تواريخ سريانه. ما حُفظ قبل وجود التاريخ يسري من يوم حفظه.</summary>
    public static async Task<AttendancePolicy> LoadPolicyAsync(SqlConnection central, SqlTransaction? transaction, Guid business, CancellationToken cancellationToken)
    {
        var versions = await ListAsync(
            Command(central, transaction, "SELECT ScopeType, ScopeID, EffectiveFrom, CreatedAt, LogID, NewSettings FROM dbo.StaffAttendanceSettingsLog WHERE BusinessID = @business;", ("@business", business)),
            reader => new AttendancePolicy.Version(
                reader.GetString(0), reader.GetGuid(1),
                reader.IsDBNull(2) ? AttendanceRules.LocalDay(Utc(reader, 3), Zone) : DateOnly.FromDateTime(reader.GetDateTime(2)),
                reader.GetInt64(4), AttendanceSettings.Parse(reader.GetString(5))),
            cancellationToken);
        var members = await ListAsync(
            Command(central, transaction,
                """
                SELECT member.GroupID, member.EmployeeID, team.Priority, member.FromDate, member.ToDate
                FROM dbo.StaffAttendanceGroupMembers AS member
                INNER JOIN dbo.StaffAttendanceGroups AS team ON team.GroupID = member.GroupID
                WHERE member.BusinessID = @business;
                """, ("@business", business)),
            reader => new AttendancePolicy.Member(
                reader.GetGuid(0), reader.GetGuid(1), reader.GetInt32(2), DateOnly.FromDateTime(reader.GetDateTime(3)), reader.IsDBNull(4) ? null : DateOnly.FromDateTime(reader.GetDateTime(4))),
            cancellationToken);
        return new(versions, members);
    }

    /// <summary>كل تعديل على دوام موظف يجري واحداً بعد الآخر: ضغطات متكررة، هاتفان، أو موافقتان معاً.</summary>
    public static async Task LockEmployeeAsync(SqlConnection central, SqlTransaction transaction, Guid employee, CancellationToken cancellationToken)
    {
        await using var gate = Command(central, transaction,
            """
            DECLARE @result int;
            EXEC @result = sp_getapplock @Resource = @key, @LockMode = N'Exclusive', @LockOwner = N'Transaction', @LockTimeout = 10000;
            SELECT @result;
            """, ("@key", $"attendance:{employee:N}"));
        if (Convert.ToInt32(await gate.ExecuteScalarAsync(cancellationToken)) < 0)
        {
            throw new AttendanceException("يجري تعديل دوام هذا الموظف الآن. أعد المحاولة.", StatusCodes.Status409Conflict);
        }
    }

    public static Task WriteLogAsync(
        SqlConnection central, SqlTransaction transaction, Guid business, AttendancePeriod period, string action, string source,
        DateTime? newIn, DateTime? newOut, Guid? requestId, string? reason, Guid actorId, string actorName, CancellationToken cancellationToken) =>
        RunAsync(
            Command(central, transaction,
                """
                INSERT INTO dbo.StaffAttendanceLog
                    (BusinessID, AttendanceID, EmployeeID, EmployeeName, BranchID, WorkDate, Action, Source, OldIn, OldOut, NewIn, NewOut, RequestID, Reason, ActorID, ActorName)
                VALUES (@business, @id, @employee, @employeeName, @branch, @day, @action, @source, @oldIn, @oldOut, @newIn, @newOut, @request, @reason, @actor, @actorName);
                """,
                ("@business", business), ("@id", period.Id), ("@employee", period.EmployeeId), ("@employeeName", period.EmployeeName), ("@branch", period.BranchId),
                ("@day", period.WorkDate), ("@action", action), ("@source", source), ("@actor", actorId), ("@actorName", actorName))
                .With("@oldIn", SqlDbType.DateTime2, action == "Create" ? null : period.InAt)
                .With("@oldOut", SqlDbType.DateTime2, action == "Create" ? null : period.OutAt)
                .With("@newIn", SqlDbType.DateTime2, newIn)
                .With("@newOut", SqlDbType.DateTime2, newOut)
                .With("@request", SqlDbType.UniqueIdentifier, requestId)
                .With("@reason", SqlDbType.NVarChar, reason),
            cancellationToken);
}
