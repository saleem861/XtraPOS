using System.Data;
using System.Globalization;
using System.Text.Json;
using Microsoft.Data.SqlClient;
using XtraPOS.Api.Security;
using XtraPOS.Api.Sync;
using XtraPOS.Api.Data;

namespace XtraPOS.Api.Audit;

public sealed class StaffAuditException(string message, int statusCode = StatusCodes.Status400BadRequest) : Exception(message)
{
    public int StatusCode { get; } = statusCode;
}

public sealed record StaffAuditCheck(
    Guid CheckId,
    Guid? BranchId,
    string? BranchName,
    int? StationNumber,
    Guid EmployeeId,
    string EmployeeName,
    string Role,
    string ItemCode,
    string ItemName,
    DateOnly CheckDate,
    string? Reference,
    string? Methods,
    decimal? Expected,
    decimal? Actual,
    decimal? Difference,
    string Status,
    string StatusText,
    bool Responsible,
    bool Severe,
    string? FollowUp,
    string? Note,
    string? Evidence,
    string? AssigneeName,
    DateOnly? DueDate,
    bool Overdue,
    string AuditorName,
    DateTime CreatedAt,
    DateTime? UpdatedAt,
    string? UpdatedByName);

/// <summary>
/// «التدقيق والمراجعة ← تقييم الموظفين»: المدققة (المشرف أو المدير) تسجّل فحوص بطاقة وظيفة الموظف، والنظام يحسب
/// العلامة من 100 والتغطية والعجز والزيادة. كل شيء على المركز. لا حذف: كل تعديل يُحفظ في السجل.
/// المدير يرى كل الفروع ويعتمد النتيجة الشهرية المكتملة؛ المشرف فرعه. لا أحد يدقق نفسه أو يعتمد علامته.
/// </summary>
public sealed class StaffAuditService(SyncEndpointStore endpoints, ILogger<StaffAuditService> logger)
{
    public const string CentralRequired = "تقييم الموظفين يُحفظ على المركز، والمركز غير متاح الآن.";
    public const string MigrationMissing = "قاعدة المركز لم تُحدَّث بعد لتقييم الموظفين (الترحيل 087).";
    private static readonly TimeSpan CentralTimeout = TimeSpan.FromSeconds(8);
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public sealed class CheckRequest
    {
        public Guid EmployeeId { get; set; }
        public string? Role { get; set; }
        public string? ItemCode { get; set; }
        public Guid? BranchId { get; set; }
        public int? StationNumber { get; set; }
        public DateOnly? CheckDate { get; set; }
        public string? Reference { get; set; }
        public string? Methods { get; set; }
        public decimal? Expected { get; set; }
        public decimal? Actual { get; set; }
        public string? Status { get; set; }
        public bool Responsible { get; set; }
        public bool Severe { get; set; }
        public string? FollowUp { get; set; }
        public string? Note { get; set; }
        public string? Evidence { get; set; }
        public string? AssigneeName { get; set; }
        public DateOnly? DueDate { get; set; }
    }

    public sealed class ApproveRequest
    {
        public Guid EmployeeId { get; set; }
        public string? Role { get; set; }
        public string? Month { get; set; }
    }

    public async Task<object> SetupAsync(PosDeviceContext actor, bool manageAll, CancellationToken cancellationToken)
    {
        await using var central = await RequireCentralAsync(cancellationToken);
        var branches = new List<object>();
        await using (var command = new SqlCommand(
            """
            SELECT BranchID, BranchName FROM (
                SELECT BranchID, BranchName, ROW_NUMBER() OVER (PARTITION BY BranchName ORDER BY BranchID) AS RowNumber FROM dbo.Branches
            ) AS ranked WHERE RowNumber = 1 ORDER BY BranchName;
            """,
            central))
        await using (var reader = await command.ExecuteReaderAsync(cancellationToken))
        {
            while (await reader.ReadAsync(cancellationToken))
            {
                var id = reader.GetGuid(0);
                if (!manageAll && id != actor.BranchId) continue;
                branches.Add(new { id, name = reader.IsDBNull(1) ? "" : reader.GetString(1) });
            }
        }

        var employees = new List<object>();
        await using (var command = new SqlCommand(
            "SELECT UserID, DisplayName, EmployeeNumber FROM dbo.Users WHERE IsActive = 1 ORDER BY DisplayName;",
            central))
        await using (var reader = await command.ExecuteReaderAsync(cancellationToken))
        {
            while (await reader.ReadAsync(cancellationToken))
            {
                employees.Add(new
                {
                    id = reader.GetGuid(0),
                    name = reader.GetString(1),
                    number = reader.IsDBNull(2) ? null : reader.GetString(2).Trim(),
                    isSelf = reader.GetGuid(0) == actor.UserId,
                });
            }
        }

        return new
        {
            canManageAll = manageAll,
            canApprove = manageAll,
            scopedBranchId = manageAll ? (Guid?)null : actor.BranchId,
            roles = StaffAuditRules.Roles,
            statuses = StaffAuditRules.Statuses.Select(status => new { code = status, name = StaffAuditRules.StatusText(status) }),
            branches,
            employees,
        };
    }

    public async Task<object> ChecksAsync(PosDeviceContext actor, bool manageAll, Guid employeeId, string? role, string? month, Guid? branchId, CancellationToken cancellationToken)
    {
        var card = StaffAuditRules.Role(role) ?? throw new StaffAuditException("اختر صفة الموظف.");
        if (employeeId == Guid.Empty) throw new StaffAuditException("اختر الموظف.");
        var start = ParseMonth(month);
        await using var central = await RequireCentralAsync(cancellationToken);
        var scope = manageAll ? branchId : actor.BranchId;
        var checks = await ReadChecksAsync(central, actor.BusinessId, employeeId, card.Code, start, start.AddMonths(1), scope, cancellationToken);
        var score = StaffAuditRules.Score(card.Code, checks.Select(Facts));
        var approval = await ReadApprovalAsync(central, actor.BusinessId, employeeId, card.Code, start, cancellationToken);
        return new
        {
            month = start.ToString("yyyy-MM", CultureInfo.InvariantCulture),
            role = card,
            score,
            approval,
            checks,
            isSelf = employeeId == actor.UserId,
            // الاعتماد يكون على كل فروع الموظف: المدير، بلا تصفية فرع، والنتيجة مكتملة، وليس الموظف نفسه.
            canApprove = manageAll && scope is null && employeeId != actor.UserId && score.State == StaffAuditRules.StateFinal && approval is null,
        };
    }

    /// <summary>تقرير الشهر: لكل موظف وصفة له فحوص، العلامة والتغطية والعجز والزيادة والمخالفات الجسيمة والاعتماد.</summary>
    public async Task<object> OverviewAsync(PosDeviceContext actor, bool manageAll, string? month, Guid? branchId, CancellationToken cancellationToken)
    {
        var start = ParseMonth(month);
        await using var central = await RequireCentralAsync(cancellationToken);
        var scope = manageAll ? branchId : actor.BranchId;
        var checks = await ReadChecksAsync(central, actor.BusinessId, null, null, start, start.AddMonths(1), scope, cancellationToken);
        var rows = new List<object>();
        foreach (var group in checks.GroupBy(check => (check.EmployeeId, check.Role)).OrderBy(group => group.First().EmployeeName, StringComparer.CurrentCulture))
        {
            var score = StaffAuditRules.Score(group.Key.Role, group.Select(Facts));
            var approval = await ReadApprovalAsync(central, actor.BusinessId, group.Key.EmployeeId, group.Key.Role, start, cancellationToken);
            rows.Add(new
            {
                employeeId = group.Key.EmployeeId,
                employeeName = group.First().EmployeeName,
                role = group.Key.Role,
                roleName = StaffAuditRules.Role(group.Key.Role)?.Name ?? group.Key.Role,
                checks = group.Count(),
                score,
                approved = approval is not null,
                openCases = group.Count(check => check.Status is StaffAuditRules.Inquiry || check.Status == StaffAuditRules.Mismatch && check.FollowUp != StaffAuditRules.FollowUpCorrected),
                overdue = group.Count(check => check.Overdue),
            });
        }

        return new { month = start.ToString("yyyy-MM", CultureInfo.InvariantCulture), rows };
    }

    public async Task<object> SaveAsync(PosDeviceContext actor, bool manageAll, Guid? checkId, CheckRequest request, CancellationToken cancellationToken)
    {
        var role = request.Role?.Trim();
        var status = request.Status?.Trim();
        var followUp = string.IsNullOrWhiteSpace(request.FollowUp) ? null : request.FollowUp.Trim();
        var error = StaffAuditRules.Validate(role, request.ItemCode, status, request.Note, followUp, request.Expected, request.Actual);
        if (error is not null) throw new StaffAuditException(error);
        if (request.EmployeeId == Guid.Empty) throw new StaffAuditException("اختر الموظف.");
        if (request.EmployeeId == actor.UserId) throw new StaffAuditException("لا يدقق الموظف عمله بنفسه. يسجّل الفحص مدقق آخر.", StatusCodes.Status403Forbidden);
        var date = request.CheckDate ?? throw new StaffAuditException("حدّد تاريخ العملية.");
        var today = DateOnly.FromDateTime(DateTime.UtcNow.AddHours(3));
        if (date > today) throw new StaffAuditException("تاريخ العملية في المستقبل.");
        var branchId = manageAll ? request.BranchId : actor.BranchId;
        var mismatch = status == StaffAuditRules.Mismatch;

        await using var central = await RequireCentralAsync(cancellationToken);
        var employeeName = await EmployeeNameAsync(central, request.EmployeeId, cancellationToken)
            ?? throw new StaffAuditException("الموظف غير موجود.", StatusCodes.Status404NotFound);
        var branchName = branchId is Guid branch ? await BranchNameAsync(central, branch, cancellationToken) : null;
        if (branchId is not null && branchName is null) throw new StaffAuditException("الفرع غير موجود.");

        var values = new Dictionary<string, object?>
        {
            ["BranchID"] = branchId,
            ["BranchName"] = branchName,
            ["StationNumber"] = request.StationNumber is > 0 ? request.StationNumber : null,
            ["EmployeeID"] = request.EmployeeId,
            ["EmployeeName"] = Trim(employeeName, 150),
            ["RoleCode"] = role,
            ["ItemCode"] = request.ItemCode!.Trim(),
            ["CheckDate"] = date.ToDateTime(TimeOnly.MinValue),
            ["Reference"] = Text(request.Reference, 150),
            ["Methods"] = Text(request.Methods, 200),
            ["Expected"] = Round(request.Expected),
            ["Actual"] = Round(request.Actual),
            ["Status"] = status,
            ["Responsible"] = mismatch && request.Responsible,
            ["Severe"] = mismatch && request.Severe,
            ["FollowUp"] = followUp,
            ["Note"] = Text(request.Note, 1000),
            ["Evidence"] = Text(request.Evidence, 500),
            ["AssigneeName"] = Text(request.AssigneeName, 150),
            ["DueDate"] = request.DueDate?.ToDateTime(TimeOnly.MinValue),
        };
        var actorName = Trim(string.IsNullOrWhiteSpace(actor.DisplayName) ? "—" : actor.DisplayName.Trim(), 150);

        await using var transaction = (SqlTransaction)await central.BeginTransactionAsync(cancellationToken);
        Guid id;
        Dictionary<string, object?>? before = null;
        if (checkId is Guid existing)
        {
            before = await ReadRawAsync(central, transaction, actor.BusinessId, existing, cancellationToken)
                ?? throw new StaffAuditException("الفحص غير موجود.", StatusCodes.Status404NotFound);
            if (!manageAll && before["BranchID"] as Guid? != actor.BranchId)
            {
                throw new StaffAuditException("المشرف يعدّل فحوص فرعه فقط.", StatusCodes.Status403Forbidden);
            }

            id = existing;
            var sets = string.Join(", ", values.Keys.Select(key => $"{key} = @{key}"));
            await using var update = new SqlCommand(
                $"UPDATE dbo.StaffAuditChecks SET {sets}, UpdatedAt = SYSUTCDATETIME(), UpdatedByName = @actorName WHERE CheckID = @id AND BusinessID = @business;",
                central,
                transaction);
            Bind(update, values);
            update.Parameters.Add("@actorName", SqlDbType.NVarChar, 150).Value = actorName;
            update.Parameters.Add("@id", SqlDbType.UniqueIdentifier).Value = id;
            update.Parameters.Add("@business", SqlDbType.UniqueIdentifier).Value = actor.BusinessId;
            await update.ExecuteNonQueryAsync(cancellationToken);
        }
        else
        {
            id = Guid.NewGuid();
            await using var insert = new SqlCommand(
                $"""
                INSERT INTO dbo.StaffAuditChecks (CheckID, BusinessID, AuditorID, AuditorName, {string.Join(", ", values.Keys)})
                VALUES (@id, @business, @actor, @actorName, {string.Join(", ", values.Keys.Select(key => "@" + key))});
                """,
                central,
                transaction);
            Bind(insert, values);
            insert.Parameters.Add("@id", SqlDbType.UniqueIdentifier).Value = id;
            insert.Parameters.Add("@business", SqlDbType.UniqueIdentifier).Value = actor.BusinessId;
            insert.Parameters.Add("@actor", SqlDbType.UniqueIdentifier).Value = actor.UserId;
            insert.Parameters.Add("@actorName", SqlDbType.NVarChar, 150).Value = actorName;
            await insert.ExecuteNonQueryAsync(cancellationToken);
        }

        var changes = Changes(before, values);
        if (before is not null && changes.Count == 0)
        {
            await transaction.RollbackAsync(cancellationToken);
            return new { checkId = id, message = "لا تغيير." };
        }

        await using (var history = new SqlCommand(
            """
            INSERT INTO dbo.StaffAuditCheckHistory (CheckID, ChangedByID, ChangedByName, Action, Changes)
            VALUES (@id, @actor, @actorName, @action, @changes);
            """,
            central,
            transaction))
        {
            history.Parameters.Add("@id", SqlDbType.UniqueIdentifier).Value = id;
            history.Parameters.Add("@actor", SqlDbType.UniqueIdentifier).Value = actor.UserId;
            history.Parameters.Add("@actorName", SqlDbType.NVarChar, 150).Value = actorName;
            history.Parameters.Add("@action", SqlDbType.NVarChar, 20).Value = before is null ? "Create" : "Update";
            history.Parameters.Add("@changes", SqlDbType.NVarChar, -1).Value = JsonSerializer.Serialize(changes, Json);
            await history.ExecuteNonQueryAsync(cancellationToken);
        }

        // تغيّر فحص في شهر معتمد: يُلغى الاعتماد (يبقى محفوظاً) ويُعاد الحساب.
        var months = new HashSet<DateTime> { StaffAuditRules.MonthStart(date).ToDateTime(TimeOnly.MinValue) };
        var employees = new HashSet<(Guid, string)> { (request.EmployeeId, role!) };
        if (before is not null)
        {
            months.Add(StaffAuditRules.MonthStart(DateOnly.FromDateTime((DateTime)before["CheckDate"]!)).ToDateTime(TimeOnly.MinValue));
            employees.Add(((Guid)before["EmployeeID"]!, (string)before["RoleCode"]!));
        }

        var revoked = 0;
        foreach (var (employee, code) in employees)
        {
            foreach (var monthStart in months)
            {
                await using var revoke = new SqlCommand(
                    """
                    UPDATE dbo.StaffAuditApprovals SET RevokedAt = SYSUTCDATETIME(), RevokedReason = @reason
                    WHERE BusinessID = @business AND EmployeeID = @employee AND RoleCode = @role AND PeriodMonth = @month AND RevokedAt IS NULL;
                    """,
                    central,
                    transaction);
                revoke.Parameters.Add("@reason", SqlDbType.NVarChar, 300).Value = Trim($"تعديل فحص بواسطة {actorName}", 300);
                revoke.Parameters.Add("@business", SqlDbType.UniqueIdentifier).Value = actor.BusinessId;
                revoke.Parameters.Add("@employee", SqlDbType.UniqueIdentifier).Value = employee;
                revoke.Parameters.Add("@role", SqlDbType.NVarChar, 20).Value = code;
                revoke.Parameters.Add("@month", SqlDbType.Date).Value = monthStart;
                revoked += await revoke.ExecuteNonQueryAsync(cancellationToken);
            }
        }

        await transaction.CommitAsync(cancellationToken);
        return new
        {
            checkId = id,
            message = (before is null ? "حُفظ الفحص." : "حُفظ التعديل، والقيم السابقة في السجل.")
                + (revoked > 0 ? " أُلغي اعتماد علامة الشهر وتحتاج اعتماداً جديداً." : ""),
        };
    }

    public async Task<object> HistoryAsync(PosDeviceContext actor, bool manageAll, Guid checkId, CancellationToken cancellationToken)
    {
        await using var central = await RequireCentralAsync(cancellationToken);
        var raw = await ReadRawAsync(central, null, actor.BusinessId, checkId, cancellationToken)
            ?? throw new StaffAuditException("الفحص غير موجود.", StatusCodes.Status404NotFound);
        if (!manageAll && raw["BranchID"] as Guid? != actor.BranchId) throw new StaffAuditException("الفحص من فرع آخر.", StatusCodes.Status403Forbidden);
        var rows = new List<object>();
        await using var command = new SqlCommand(
            "SELECT ChangedAt, ChangedByName, Action, Changes FROM dbo.StaffAuditCheckHistory WHERE CheckID = @id ORDER BY ChangedAt, HistoryID;",
            central);
        command.Parameters.Add("@id", SqlDbType.UniqueIdentifier).Value = checkId;
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            rows.Add(new
            {
                changedAt = DateTime.SpecifyKind(reader.GetDateTime(0), DateTimeKind.Utc),
                changedBy = reader.GetString(1),
                action = reader.GetString(2),
                changes = JsonSerializer.Deserialize<Dictionary<string, HistoryChange>>(reader.GetString(3), Json),
            });
        }

        return new { rows };
    }

    public async Task<object> ApproveAsync(PosDeviceContext actor, bool manageAll, ApproveRequest request, CancellationToken cancellationToken)
    {
        if (!manageAll) throw new StaffAuditException("اعتماد العلامة للمدير فقط.", StatusCodes.Status403Forbidden);
        var card = StaffAuditRules.Role(request.Role) ?? throw new StaffAuditException("اختر صفة الموظف.");
        if (request.EmployeeId == Guid.Empty) throw new StaffAuditException("اختر الموظف.");
        if (request.EmployeeId == actor.UserId) throw new StaffAuditException("لا يعتمد أحد علامته بنفسه. يعتمدها المالك أو مراجع مستقل.", StatusCodes.Status403Forbidden);
        var start = ParseMonth(request.Month);
        await using var central = await RequireCentralAsync(cancellationToken);
        var checks = await ReadChecksAsync(central, actor.BusinessId, request.EmployeeId, card.Code, start, start.AddMonths(1), null, cancellationToken);
        var score = StaffAuditRules.Score(card.Code, checks.Select(Facts));
        if (score.State != StaffAuditRules.StateFinal || score.Score is not decimal value)
        {
            throw new StaffAuditException("النتيجة أولية: احسم كل الفحوص وكل بنود البطاقة (أو اعتمد «لا ينطبق») قبل الاعتماد.", StatusCodes.Status409Conflict);
        }

        if (await ReadApprovalAsync(central, actor.BusinessId, request.EmployeeId, card.Code, start, cancellationToken) is not null)
        {
            throw new StaffAuditException("علامة هذا الشهر معتمدة مسبقاً.", StatusCodes.Status409Conflict);
        }

        await using var insert = new SqlCommand(
            """
            INSERT INTO dbo.StaffAuditApprovals (ApprovalID, BusinessID, EmployeeID, RoleCode, PeriodMonth, Score, Grade, Coverage, DecidedCount, Snapshot, ApprovedByID, ApprovedByName)
            VALUES (NEWID(), @business, @employee, @role, @month, @score, @grade, @coverage, @decided, @snapshot, @actor, @actorName);
            """,
            central);
        insert.Parameters.Add("@business", SqlDbType.UniqueIdentifier).Value = actor.BusinessId;
        insert.Parameters.Add("@employee", SqlDbType.UniqueIdentifier).Value = request.EmployeeId;
        insert.Parameters.Add("@role", SqlDbType.NVarChar, 20).Value = card.Code;
        insert.Parameters.Add("@month", SqlDbType.Date).Value = start.ToDateTime(TimeOnly.MinValue);
        AddDecimal(insert, "@score", value, 5, 1);
        insert.Parameters.Add("@grade", SqlDbType.NVarChar, 50).Value = score.Grade ?? "";
        AddDecimal(insert, "@coverage", score.Coverage, 5, 1);
        insert.Parameters.Add("@decided", SqlDbType.Int).Value = score.Decided;
        insert.Parameters.Add("@snapshot", SqlDbType.NVarChar, -1).Value = JsonSerializer.Serialize(new { score, checks }, Json);
        insert.Parameters.Add("@actor", SqlDbType.UniqueIdentifier).Value = actor.UserId;
        insert.Parameters.Add("@actorName", SqlDbType.NVarChar, 150).Value = Trim(string.IsNullOrWhiteSpace(actor.DisplayName) ? "—" : actor.DisplayName.Trim(), 150);
        await insert.ExecuteNonQueryAsync(cancellationToken);
        return new { message = $"اعتُمدت العلامة {value.ToString("0.0", CultureInfo.InvariantCulture)} ({score.Grade})." };
    }

    public sealed record HistoryChange(string? From, string? To);

    public static Dictionary<string, HistoryChange> Changes(Dictionary<string, object?>? before, Dictionary<string, object?> after)
    {
        var result = new Dictionary<string, HistoryChange>(StringComparer.Ordinal);
        foreach (var (key, value) in after)
        {
            var next = Show(value);
            var previous = before is null ? null : Show(before.GetValueOrDefault(key));
            if (before is null ? next is not null : !string.Equals(previous, next, StringComparison.Ordinal))
            {
                result[key] = new HistoryChange(previous, next);
            }
        }

        return result;
    }

    private static string? Show(object? value) => value switch
    {
        null or DBNull => null,
        bool flag => flag ? "نعم" : "لا",
        DateTime date => date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
        decimal number => number.ToString("0.####", CultureInfo.InvariantCulture),
        _ => Convert.ToString(value, CultureInfo.InvariantCulture),
    };

    private static StaffAuditCheckFacts Facts(StaffAuditCheck check) =>
        new(check.ItemCode, check.Status, check.Responsible, check.Severe, check.Expected, check.Actual);

    public static DateOnly ParseMonth(string? month)
    {
        if (!string.IsNullOrWhiteSpace(month)
            && DateOnly.TryParseExact(month.Trim() + "-01", "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var parsed))
        {
            return parsed;
        }

        return StaffAuditRules.MonthStart(DateOnly.FromDateTime(DateTime.UtcNow.AddHours(3)));
    }

    private static async Task<List<StaffAuditCheck>> ReadChecksAsync(
        SqlConnection central,
        Guid businessId,
        Guid? employeeId,
        string? role,
        DateOnly from,
        DateOnly to,
        Guid? branchId,
        CancellationToken cancellationToken)
    {
        await using var command = new SqlCommand(
            """
            SELECT TOP (5000) CheckID, BranchID, BranchName, StationNumber, EmployeeID, EmployeeName, RoleCode, ItemCode, CheckDate,
                   Reference, Methods, Expected, Actual, Status, Responsible, Severe, FollowUp, Note, Evidence, AssigneeName, DueDate,
                   AuditorName, CreatedAt, UpdatedAt, UpdatedByName
            FROM dbo.StaffAuditChecks
            WHERE BusinessID = @business AND CheckDate >= @from AND CheckDate < @to
              AND (@employee IS NULL OR EmployeeID = @employee)
              AND (@role IS NULL OR RoleCode = @role)
              AND (@branch IS NULL OR BranchID = @branch)
            ORDER BY CheckDate DESC, CreatedAt DESC;
            """,
            central);
        command.Parameters.Add("@business", SqlDbType.UniqueIdentifier).Value = businessId;
        command.Parameters.Add("@from", SqlDbType.Date).Value = from.ToDateTime(TimeOnly.MinValue);
        command.Parameters.Add("@to", SqlDbType.Date).Value = to.ToDateTime(TimeOnly.MinValue);
        command.Parameters.Add("@employee", SqlDbType.UniqueIdentifier).Value = (object?)employeeId ?? DBNull.Value;
        command.Parameters.Add("@role", SqlDbType.NVarChar, 20).Value = (object?)role ?? DBNull.Value;
        command.Parameters.Add("@branch", SqlDbType.UniqueIdentifier).Value = (object?)branchId ?? DBNull.Value;
        var today = DateOnly.FromDateTime(DateTime.UtcNow.AddHours(3));
        var result = new List<StaffAuditCheck>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            decimal? Dec(int index) => reader.IsDBNull(index) ? null : reader.GetDecimal(index);
            string? Str(int index) => reader.IsDBNull(index) ? null : reader.GetString(index);
            var roleCode = reader.GetString(6);
            var itemCode = reader.GetString(7);
            var status = reader.GetString(13);
            var followUp = Str(16);
            DateOnly? due = reader.IsDBNull(20) ? null : DateOnly.FromDateTime(reader.GetDateTime(20));
            var open = status is StaffAuditRules.Inquiry or StaffAuditRules.Pending
                || status == StaffAuditRules.Mismatch && followUp != StaffAuditRules.FollowUpCorrected;
            result.Add(new StaffAuditCheck(
                reader.GetGuid(0),
                reader.IsDBNull(1) ? null : reader.GetGuid(1),
                Str(2),
                reader.IsDBNull(3) ? null : reader.GetInt32(3),
                reader.GetGuid(4),
                reader.GetString(5),
                roleCode,
                itemCode,
                StaffAuditRules.Item(roleCode, itemCode)?.Name ?? itemCode,
                DateOnly.FromDateTime(reader.GetDateTime(8)),
                Str(9),
                Str(10),
                Dec(11),
                Dec(12),
                StaffAuditRules.Difference(Dec(11), Dec(12)),
                status,
                StaffAuditRules.StatusText(status),
                reader.GetBoolean(14),
                reader.GetBoolean(15),
                followUp,
                Str(17),
                Str(18),
                Str(19),
                due,
                open && due is DateOnly dueDate && dueDate < today,
                reader.GetString(21),
                DateTime.SpecifyKind(reader.GetDateTime(22), DateTimeKind.Utc),
                reader.IsDBNull(23) ? null : DateTime.SpecifyKind(reader.GetDateTime(23), DateTimeKind.Utc),
                Str(24)));
        }

        return result;
    }

    private static async Task<Dictionary<string, object?>?> ReadRawAsync(SqlConnection central, SqlTransaction? transaction, Guid businessId, Guid checkId, CancellationToken cancellationToken)
    {
        await using var command = new SqlCommand(
            """
            SELECT BranchID, BranchName, StationNumber, EmployeeID, EmployeeName, RoleCode, ItemCode, CheckDate, Reference, Methods,
                   Expected, Actual, Status, Responsible, Severe, FollowUp, Note, Evidence, AssigneeName, DueDate
            FROM dbo.StaffAuditChecks WITH (UPDLOCK) WHERE CheckID = @id AND BusinessID = @business;
            """,
            central,
            transaction);
        command.Parameters.Add("@id", SqlDbType.UniqueIdentifier).Value = checkId;
        command.Parameters.Add("@business", SqlDbType.UniqueIdentifier).Value = businessId;
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken)) return null;
        var row = new Dictionary<string, object?>(StringComparer.Ordinal);
        for (var index = 0; index < reader.FieldCount; index++)
        {
            row[reader.GetName(index)] = reader.IsDBNull(index) ? null : reader.GetValue(index);
        }

        return row;
    }

    private static async Task<object?> ReadApprovalAsync(SqlConnection central, Guid businessId, Guid employeeId, string role, DateOnly month, CancellationToken cancellationToken)
    {
        await using var command = new SqlCommand(
            """
            SELECT TOP (1) Score, Grade, Coverage, ApprovedByName, ApprovedAt FROM dbo.StaffAuditApprovals
            WHERE BusinessID = @business AND EmployeeID = @employee AND RoleCode = @role AND PeriodMonth = @month AND RevokedAt IS NULL
            ORDER BY ApprovedAt DESC;
            """,
            central);
        command.Parameters.Add("@business", SqlDbType.UniqueIdentifier).Value = businessId;
        command.Parameters.Add("@employee", SqlDbType.UniqueIdentifier).Value = employeeId;
        command.Parameters.Add("@role", SqlDbType.NVarChar, 20).Value = role;
        command.Parameters.Add("@month", SqlDbType.Date).Value = month.ToDateTime(TimeOnly.MinValue);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken)) return null;
        return new
        {
            score = reader.GetDecimal(0),
            grade = reader.GetString(1),
            coverage = reader.GetDecimal(2),
            approvedBy = reader.GetString(3),
            approvedAt = DateTime.SpecifyKind(reader.GetDateTime(4), DateTimeKind.Utc),
        };
    }

    private static async Task<string?> EmployeeNameAsync(SqlConnection central, Guid userId, CancellationToken cancellationToken)
    {
        await using var command = new SqlCommand("SELECT DisplayName FROM dbo.Users WHERE UserID = @id;", central);
        command.Parameters.Add("@id", SqlDbType.UniqueIdentifier).Value = userId;
        return await command.ExecuteScalarAsync(cancellationToken) as string;
    }

    private static async Task<string?> BranchNameAsync(SqlConnection central, Guid branchId, CancellationToken cancellationToken)
    {
        await using var command = new SqlCommand("SELECT BranchName FROM dbo.Branches WHERE BranchID = @id;", central);
        command.Parameters.Add("@id", SqlDbType.UniqueIdentifier).Value = branchId;
        return await command.ExecuteScalarAsync(cancellationToken) as string;
    }

    private static void Bind(SqlCommand command, Dictionary<string, object?> values)
    {
        foreach (var (key, value) in values)
        {
            var name = "@" + key;
            switch (key)
            {
                case "Expected" or "Actual":
                    AddDecimal(command, name, value as decimal?, 19, 4);
                    break;
                case "CheckDate" or "DueDate":
                    command.Parameters.Add(name, SqlDbType.Date).Value = value ?? DBNull.Value;
                    break;
                case "BranchID" or "EmployeeID":
                    command.Parameters.Add(name, SqlDbType.UniqueIdentifier).Value = value ?? DBNull.Value;
                    break;
                case "StationNumber":
                    command.Parameters.Add(name, SqlDbType.Int).Value = value ?? DBNull.Value;
                    break;
                case "Responsible" or "Severe":
                    command.Parameters.Add(name, SqlDbType.Bit).Value = value ?? false;
                    break;
                default:
                    command.Parameters.Add(name, SqlDbType.NVarChar, -1).Value = value ?? DBNull.Value;
                    break;
            }
        }
    }

    private static void AddDecimal(SqlCommand command, string name, decimal? value, byte precision, byte scale)
    {
        var parameter = command.Parameters.Add(name, SqlDbType.Decimal);
        parameter.Precision = precision;
        parameter.Scale = scale;
        parameter.Value = (object?)value ?? DBNull.Value;
    }

    private static decimal? Round(decimal? value) => value is decimal number ? Math.Round(number, 4, MidpointRounding.AwayFromZero) : null;

    private static string? Text(string? value, int max) => string.IsNullOrWhiteSpace(value) ? null : Trim(value.Trim(), max);

    private static string Trim(string value, int max) => value.Length > max ? value[..max] : value;

    private async Task<SqlConnection> RequireCentralAsync(CancellationToken cancellationToken)
    {
        var central = await OpenCentralAsync(cancellationToken)
            ?? throw new StaffAuditException(CentralRequired, StatusCodes.Status503ServiceUnavailable);
        await using var check = new SqlCommand(
            "SELECT CASE WHEN OBJECT_ID(N'dbo.StaffAuditChecks', N'U') IS NULL OR OBJECT_ID(N'dbo.StaffAuditApprovals', N'U') IS NULL THEN 0 ELSE 1 END;",
            central);
        if (Convert.ToInt32(await check.ExecuteScalarAsync(cancellationToken)) != 1)
        {
            await central.DisposeAsync();
            throw new StaffAuditException(MigrationMissing, StatusCodes.Status503ServiceUnavailable);
        }

        return central;
    }

    private async Task<SqlConnection?> OpenCentralAsync(CancellationToken cancellationToken)
    {
        if (CentralReachability.IsOffline) return null;
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(CentralTimeout);
        try
        {
            // الحاسوب التابع بلا قاعدة: المركز هو قاعدة طلبه نفسها.
            var settings = XtraPOS.Api.CentralHost.CentralFollowerRoute.Current?.Central
                ?? await endpoints.ReadSettingsAsync(DatabaseRole.Central, timeout.Token);
            if (settings is null) return null;
            var builder = new SqlConnectionStringBuilder(settings.BuildConnectionString(settings.DatabaseName))
            {
                ConnectTimeout = CentralReachability.ConnectTimeout((int)CentralTimeout.TotalSeconds),
            };
            var connection = new SqlConnection(builder.ConnectionString);
            try
            {
                await connection.OpenAsync(timeout.Token);
                return connection;
            }
            catch
            {
                await connection.DisposeAsync();
                throw;
            }
        }
        catch (Exception exception) when (
            exception is SqlException or InvalidOperationException or TimeoutException
            || (exception is OperationCanceledException && !cancellationToken.IsCancellationRequested))
        {
            logger.LogInformation(exception, "Central was not reachable for staff audit.");
            return null;
        }
    }
}
