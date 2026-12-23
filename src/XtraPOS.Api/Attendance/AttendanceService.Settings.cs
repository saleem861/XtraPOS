using Microsoft.Data.SqlClient;
using XtraPOS.Api.Security;
using static XtraPOS.Api.Attendance.AttendanceStore;

namespace XtraPOS.Api.Attendance;

/// <summary>
/// «إعدادات الدوام»: العامة، والمخصصة لفرع أو مجموعة أو موظف. المدير يعدّل الكل، والمشرف إعدادات فروعه إن فوّضه المدير.
/// </summary>
public sealed partial class AttendanceService
{
    public sealed record GroupRequest(Guid? Id, string? Name, int? Priority, List<Guid>? Members);

    public async Task<object> SettingsAsync(PosDeviceContext actor, bool all, string? scope, Guid? scopeId, CancellationToken cancellationToken)
    {
        await using var central = await OpenDatabaseAsync(cancellationToken);
        return await ReadSettingsAsync(central, actor, all, scope, scopeId, cancellationToken);
    }

    private static async Task<object> ReadSettingsAsync(SqlConnection central, PosDeviceContext actor, bool all, string? scope, Guid? scopeId, CancellationToken cancellationToken)
    {
        var policy = await LoadPolicyAsync(central, null, actor.BusinessId, cancellationToken);
        var today = AttendanceRules.LocalDay(await NowAsync(central, null, cancellationToken), Zone);
        var values = ScopeValues(actor, all);
        var branches = await BranchesAsync(central, values, cancellationToken);
        var employees = await EmployeesAsync(central, values, cancellationToken);
        var groups = await ListAsync(Command(central, null,
            "SELECT GroupID, GroupName, Priority FROM dbo.StaffAttendanceGroups WHERE BusinessID = @business AND IsActive = 1 ORDER BY Priority, GroupName;", ("@business", actor.BusinessId)),
            reader => (Id: reader.GetGuid(0), Name: reader.GetString(1), Priority: reader.GetInt32(2)), cancellationToken);
        var members = await ListAsync(Command(central, null,
            "SELECT GroupID, EmployeeID FROM dbo.StaffAttendanceGroupMembers WHERE BusinessID = @business AND ToDate IS NULL;", ("@business", actor.BusinessId)),
            reader => (Group: reader.GetGuid(0), Employee: reader.GetGuid(1)), cancellationToken);

        // ما يُختار منه في «الأجهزة المعتمدة»، والفروع التي ينقصها الموقع.
        var devices = await ListAsync(Command(central, null,
            $"SELECT device.DeviceID, device.DeviceName, device.BranchID FROM dbo.Devices AS device INNER JOIN dbo.Branches AS branch ON branch.BranchID = device.BranchID WHERE branch.BusinessID = @business AND device.IsActive = 1 AND {string.Format(Scope, "branch")} ORDER BY device.DeviceName;", values),
            reader => new { id = reader.GetGuid(0), name = reader.GetString(1), branchId = reader.GetGuid(2) }, cancellationToken);
        var located = (await ListAsync(Command(central, null, "SELECT BranchID, Latitude, Longitude FROM dbo.Branches WHERE BusinessID = @business AND Latitude IS NOT NULL AND Longitude IS NOT NULL;", ("@business", actor.BusinessId)),
            reader => (Id: reader.GetGuid(0), Latitude: reader.GetDecimal(1), Longitude: reader.GetDecimal(2)), cancellationToken)).ToDictionary(place => place.Id);
        var general = policy.GeneralOn(today);
        var (own, inherited) = (scope ?? AttendancePolicy.General, scopeId) switch
        {
            (AttendancePolicy.General, _) => (general, new AttendanceSettings()),
            (AttendancePolicy.Branch, Guid id) when branches.Any(branch => branch.Id == id) => (policy.Layer(AttendancePolicy.Branch, id, today), general),
            (AttendancePolicy.Group, Guid id) when groups.Any(group => group.Id == id) => (policy.Layer(AttendancePolicy.Group, id, today), general),
            (AttendancePolicy.Employee, Guid id) when employees.FirstOrDefault(employee => employee.Id == id) is { } person =>
                (policy.Layer(AttendancePolicy.Employee, id, today), policy.On(today, id, person.BranchId, withEmployee: false)),
            _ => throw new AttendanceException("النطاق غير موجود ضمن فروعك.", StatusCodes.Status404NotFound),
        };
        bool Has(string type, Guid id) => policy.Layer(type, id, today).Saved.Count > 0;
        return new
        {
            canEdit = CanEdit(all, scope, general),
            canEditAll = all,
            today,
            scope = scope ?? AttendancePolicy.General,
            id = scopeId,
            definitions = AttendanceSettings.Definitions,
            levels = AttendanceSettings.Levels,
            // العامة: كل القيم. المخصصة: ما حُدد في هذا النطاق وحده، وما سواه من inherited.
            values = scope is null or AttendancePolicy.General ? own.Effective() : own.Saved,
            inherited = inherited.Effective(),
            branches = branches.Select(branch =>
            {
                var placed = located.TryGetValue(branch.Id, out var place);
                return new { branch.Id, branch.Name, custom = Has(AttendancePolicy.Branch, branch.Id), hasLocation = placed, latitude = placed ? place.Latitude : (decimal?)null, longitude = placed ? place.Longitude : (decimal?)null };
            }),
            devices,
            groups = groups.Select(group => new
            {
                group.Id, group.Name, group.Priority, custom = Has(AttendancePolicy.Group, group.Id), members = members.Where(member => member.Group == group.Id).Select(member => member.Employee),
            }),
            employees = employees.Select(employee => new { employee.Id, employee.Name, custom = Has(AttendancePolicy.Employee, employee.Id) }),
        };
    }

    private static bool CanEdit(bool all, string? scope, AttendanceSettings general) =>
        all || (scope == AttendancePolicy.Branch && general.On("supervisorSettings")) || (scope is null or AttendancePolicy.General && general.On("supervisorGeneral"));

    /// <param name="from">تاريخ السريان. الافتراضي اليوم؛ والأقدم إجراء صريح للمدير يغيّر نتائج الأيام من ذلك التاريخ.</param>
    public async Task<object> SaveSettingsAsync(
        PosDeviceContext actor, bool all, Dictionary<string, AttendanceSettingValue> values, string? scope, Guid? scopeId, DateOnly? from, CancellationToken cancellationToken)
    {
        scope ??= AttendancePolicy.General;
        await using var central = await OpenDatabaseAsync(cancellationToken);
        var general = await LoadSettingsAsync(central, null, actor.BusinessId, cancellationToken);
        if (!CanEdit(all, scope, general)) throw new AttendanceException("تعديل هذه الإعدادات للمدير فقط.", StatusCodes.Status403Forbidden);
        // يتحقق أيضاً أن النطاق موجود ومن فروع هذا المستخدم.
        await ReadSettingsAsync(central, actor, all, scope, scopeId, cancellationToken);
        var (saved, error) = AttendanceSettings.Clean(values, scoped: scope != AttendancePolicy.General);
        if (error is not null) throw new AttendanceException(error);
        var today = AttendanceRules.LocalDay(await NowAsync(central, null, cancellationToken), Zone);
        var effective = from ?? today;
        if (effective > today) throw new AttendanceException("تاريخ السريان لا يكون بعد اليوم.");
        if (effective < today && !all) throw new AttendanceException("التطبيق على أيام سابقة للمدير فقط.", StatusCodes.Status403Forbidden);
        if (effective < today) CheckLock(general, effective);

        await RunAsync(Command(central, null,
            """
            SET XACT_ABORT ON;
            BEGIN TRANSACTION;
            DECLARE @old nvarchar(max) = (SELECT Settings FROM dbo.StaffAttendanceSettings WITH (UPDLOCK, HOLDLOCK) WHERE BusinessID = @business AND ScopeType = @scope AND ScopeID = @scopeId);
            IF @old IS NULL
                INSERT INTO dbo.StaffAttendanceSettings (BusinessID, ScopeType, ScopeID, Settings, UpdatedByID, UpdatedByName) VALUES (@business, @scope, @scopeId, @new, @actor, @name);
            ELSE
                UPDATE dbo.StaffAttendanceSettings SET Settings = @new, UpdatedAt = SYSUTCDATETIME(), UpdatedByID = @actor, UpdatedByName = @name
                WHERE BusinessID = @business AND ScopeType = @scope AND ScopeID = @scopeId;
            INSERT INTO dbo.StaffAttendanceSettingsLog (BusinessID, ScopeType, ScopeID, OldSettings, NewSettings, ActorID, ActorName, EffectiveFrom) VALUES (@business, @scope, @scopeId, @old, @new, @actor, @name, @from);
            COMMIT;
            """, ("@business", actor.BusinessId), ("@scope", scope), ("@scopeId", scope == AttendancePolicy.General ? actor.BusinessId : scopeId), ("@new", saved), ("@actor", actor.UserId), ("@name", actor.DisplayName),
            ("@from", effective)), cancellationToken);
        logger.LogInformation("Attendance settings {Scope} {ScopeId} saved by {User} from {From}.", scope, scopeId, actor.UserId, effective);
        return await ReadSettingsAsync(central, actor, all, scope, scopeId, cancellationToken);
    }

    public async Task<object> SaveGroupAsync(PosDeviceContext actor, bool all, GroupRequest request, CancellationToken cancellationToken)
    {
        if (!all) throw new AttendanceException("المجموعات للمدير فقط.", StatusCodes.Status403Forbidden);
        var name = request.Name?.Trim();
        if (string.IsNullOrEmpty(name) || name.Length > 100) throw new AttendanceException("اكتب اسم المجموعة.");
        await using var central = await OpenDatabaseAsync(cancellationToken);
        var known = (await EmployeesAsync(central, ScopeValues(actor, all), cancellationToken)).Select(employee => employee.Id).ToHashSet();
        var wanted = (request.Members ?? []).Where(known.Contains).ToHashSet();
        var today = AttendanceRules.LocalDay(await NowAsync(central, null, cancellationToken), Zone);
        var id = request.Id ?? Guid.NewGuid();
        await using var transaction = (SqlTransaction)await central.BeginTransactionAsync(cancellationToken);
        var updated = await RunAsync(Command(central, transaction,
            "UPDATE dbo.StaffAttendanceGroups WITH (UPDLOCK, HOLDLOCK) SET GroupName = @name, Priority = @priority WHERE GroupID = @id AND BusinessID = @business AND IsActive = 1;",
            ("@id", id), ("@business", actor.BusinessId), ("@name", name), ("@priority", request.Priority ?? 1)), cancellationToken);
        if (updated == 0)
        {
            if (request.Id is not null) throw new AttendanceException("المجموعة غير موجودة.", StatusCodes.Status404NotFound);
            await RunAsync(Command(central, transaction, "INSERT INTO dbo.StaffAttendanceGroups (GroupID, BusinessID, GroupName, Priority) VALUES (@id, @business, @name, @priority);",
                ("@id", id), ("@business", actor.BusinessId), ("@name", name), ("@priority", request.Priority ?? 1)), cancellationToken);
        }

        var current = await ListAsync(Command(central, transaction, "SELECT EmployeeID FROM dbo.StaffAttendanceGroupMembers WHERE GroupID = @id AND ToDate IS NULL;", ("@id", id)), reader => reader.GetGuid(0), cancellationToken);
        foreach (var gone in current.Except(wanted))
        {
            await RunAsync(Command(central, transaction, "UPDATE dbo.StaffAttendanceGroupMembers SET ToDate = @today WHERE GroupID = @id AND EmployeeID = @employee AND ToDate IS NULL;",
                ("@today", today), ("@id", id), ("@employee", gone)), cancellationToken);
        }

        foreach (var added in wanted.Except(current))
        {
            await RunAsync(Command(central, transaction, "INSERT INTO dbo.StaffAttendanceGroupMembers (BusinessID, GroupID, EmployeeID, FromDate) VALUES (@business, @id, @employee, @today);",
                ("@business", actor.BusinessId), ("@id", id), ("@employee", added), ("@today", today)), cancellationToken);
        }

        await transaction.CommitAsync(cancellationToken);
        return await ReadSettingsAsync(central, actor, all, AttendancePolicy.Group, id, cancellationToken);
    }

    /// <summary>تُخفى المجموعة ويخرج أعضاؤها من اليوم. نتائج الأيام السابقة تبقى بإعداداتها.</summary>
    public async Task<object> RemoveGroupAsync(PosDeviceContext actor, bool all, Guid id, CancellationToken cancellationToken)
    {
        if (!all) throw new AttendanceException("المجموعات للمدير فقط.", StatusCodes.Status403Forbidden);
        await using var central = await OpenDatabaseAsync(cancellationToken);
        var today = AttendanceRules.LocalDay(await NowAsync(central, null, cancellationToken), Zone);
        await RunAsync(Command(central, null,
            """
            SET XACT_ABORT ON;
            BEGIN TRANSACTION;
            UPDATE dbo.StaffAttendanceGroups SET IsActive = 0 WHERE GroupID = @id AND BusinessID = @business;
            UPDATE dbo.StaffAttendanceGroupMembers SET ToDate = @today WHERE GroupID = @id AND BusinessID = @business AND ToDate IS NULL;
            COMMIT;
            """, ("@id", id), ("@business", actor.BusinessId), ("@today", today)), cancellationToken);
        return await ReadSettingsAsync(central, actor, all, null, null, cancellationToken);
    }
}
