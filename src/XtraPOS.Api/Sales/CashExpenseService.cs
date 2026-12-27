using System.Globalization;
using Microsoft.Data.SqlClient;
using XtraPOS.Api.Data;
using XtraPOS.Api.Security;
using XtraPOS.Api.Sync;

namespace XtraPOS.Api.Sales;

public sealed record CashExpenseEmployee(Guid EmployeeId, string Name);

public sealed class CashExpenseException(string message, int statusCode) : Exception(message)
{
    public int StatusCode { get; } = statusCode;
}

/// <summary>
/// نفقات تشغيلية تُدفع من الجرار (بديل OperatingExpenses / OPEXDestinations في النظام القديم).
/// - النفقة محلية: تُحفظ في CashExpenses مع جلسة النقد فتُطرح من المتوقع فوراً، ثم تُنسخ للمركز (RelayedAt).
/// - وجهات الإنفاق بيانات رئيسية: الجديدة تُرفع للمركز وكل الفروع تسحبها (نفس DestinationID في كل القواعد).
/// </summary>
public sealed class CashExpenseService(SqlConnectionFactory connections, SyncEndpointStore endpoints, CashSessionService sessions)
{
    private static readonly TimeSpan CentralTimeout = TimeSpan.FromSeconds(5);
    public const int MaxNameLength = 100;
    public const int MaxNoteLength = 300;

    /// <summary>وجهة ثابتة «دفع تاجر» (غير فعّالة في شاشة النفقات): دفعة التاجر النقدية تخرج بها من الجرار. انظر SupplierCashPayments.sql.</summary>
    public static readonly Guid SupplierPaymentDestinationId = new("5E1A7C3D-2B9F-5C1E-9A44-7D0F3B6E2A10");
    public const string SupplierPaymentDestinationName = "دفع تاجر";

    /// <summary>وجهة ثابتة «سلفة على الراتب الشهري» على كل القواعد، وتُحسب مع الرواتب. انظر SalaryAdvanceDestination.sql.</summary>
    public static readonly Guid SalaryAdvanceDestinationId = new("3DB40A23-2C19-488E-9792-1C7F04B4BC65");
    public const string SalaryAdvanceDestinationName = "سلفة على الراتب الشهري";
    public const string SalaryAdvanceForbidden = "«سلفة على الراتب الشهري» للمدير والمشرف فقط.";

    /// <summary>وجهة ثابتة مخفية «رواتب الموظفين»: دفعة مستحق معتمد من «الرواتب والمستحقات» تخرج بها من الجرار. انظر Payroll.sql.</summary>
    public static readonly Guid EmployeeWagesDestinationId = new("7B2D9E41-6C08-5F3A-8D17-2E9A4C5B7F60");

    /// <summary>وجهتا «مكافأة» و«عمل اضافي» كما في CashExpenses.sql.</summary>
    public static readonly Guid BonusDestinationId = new("C8603A47-75A9-5B0C-912C-3275BC810C0A");
    public static readonly Guid OvertimeDestinationId = new("9E393834-91D3-531E-A477-ED6A7E155C55");

    /// <summary>ما يُصرف منها يخص موظفاً بعينه ويدخل حسابه.</summary>
    public static bool NeedsBeneficiary(Guid destination) =>
        destination == SalaryAdvanceDestinationId || destination == BonusDestinationId || destination == OvertimeDestinationId;

    /// <summary>دفعات لها شاشتها هي («دفع التجار»، «الرواتب والمستحقات»)، فليست وجهة نفقة تُختار أو تُعكس من هنا.</summary>
    public static bool HasOwnScreen(Guid destination) => destination == SupplierPaymentDestinationId || destination == EmployeeWagesDestinationId;

    /// <summary>السلفة تظهر للمدير والمشرف فقط (المالك 23 ديسمبر 2026)، حتى لو مُنح موظف آخر صلاحية النفقات.</summary>
    public static bool MaySeeSalaryAdvance(CurrentUserResponse? user) =>
        user is not null && user.Roles.Any(role => role.RoleCode is RoleCodes.Admin or RoleCodes.Supervisor);

    public const string AddDestinationForbidden = "إضافة وجهة جديدة للمدير والمشرف فقط.";

    /// <summary>إضافة وجهة (نفقات أو ميزانية) للمدير والمشرف فقط (المالك 23 ديسمبر 2026).</summary>
    public static bool MayAddDestination(CurrentUserResponse? user) => MaySeeSalaryAdvance(user);

    private static readonly string[] SalaryAdvanceWords = ["سلفه", "سلف", "علي", "من", "راتب", "الراتب", "شهري", "الشهري", "شهريه", "الشهريه"];

    public async Task<object> ScreenAsync(PosDeviceContext actor, bool seeSalaryAdvance, bool canAddDestination, CancellationToken cancellationToken)
    {
        await using var local = await OpenLocalAsync(cancellationToken);
        await RequireReadyAsync(local, cancellationToken);
        var destinations = await ReadDestinationsAsync(local, cancellationToken);
        var session = await sessions.GetCurrentAsync(actor, cancellationToken);
        IReadOnlyList<object> recent = session is null ? Array.Empty<object>() : await ReadSessionExpensesAsync(local, session.CashSessionId, seeSalaryAdvance, cancellationToken);
        var named = await HasBeneficiaryColumnAsync(local, cancellationToken);
        return new
        {
            destinations = destinations.Where(row => row.IsActive && !HasOwnScreen(row.DestinationId) && (seeSalaryAdvance || row.DestinationId != SalaryAdvanceDestinationId))
                .Select(row => new { row.DestinationId, row.Name, row.IsDefault, needsEmployee = named && NeedsBeneficiary(row.DestinationId) }),
            employees = named ? await ReadEmployeesAsync(local, actor.UserId, cancellationToken) : [],
            expenses = recent,
            canAddDestination,
        };
    }

    /// <summary>
    /// أسباب تحويل المال = وجهات الإنفاق الفعّالة نفسها (طلب المالك 23 ديسمبر 2026). تُزامَن مع المركز أولاً،
    /// فالوجهة التي أضافها المدير في أي فرع تظهر فوراً. السبب نص في ملاحظة التحويل ولا يُنشئ نفقة.
    /// </summary>
    public async Task<object> TransferReasonsAsync(bool seesSalaryAdvance, CancellationToken cancellationToken)
    {
        await using var local = await OpenLocalAsync(cancellationToken);
        await RequireReadyAsync(local, cancellationToken);
        await TrySyncDestinationsAsync(local, cancellationToken);
        var destinations = await ReadDestinationsAsync(local, cancellationToken);
        return new { reasons = ReasonNames(destinations.Where(row => row.IsActive).Select(row => (row.DestinationId, row.Name)), seesSalaryAdvance) };
    }

    /// <summary>أسماء الأسباب بترتيب الوجهات؛ «سلفة على الراتب الشهري» تُحجب عن غير المدير والمشرف.</summary>
    public static string[] ReasonNames(IEnumerable<(Guid Id, string Name)> destinations, bool seesSalaryAdvance) =>
        destinations.Where(row => seesSalaryAdvance || row.Id != SalaryAdvanceDestinationId).Select(row => row.Name).ToArray();

    public async Task<object> AddDestinationAsync(string? name, CancellationToken cancellationToken)
    {
        var clean = CleanName(name);
        if (clean.Length == 0)
        {
            throw new CashExpenseException("اكتب اسم وجهة الإنفاق.", StatusCodes.Status400BadRequest);
        }

        await using var local = await OpenLocalAsync(cancellationToken);
        await RequireReadyAsync(local, cancellationToken);
        var existing = (await ReadDestinationsAsync(local, cancellationToken))
            .FirstOrDefault(row => IsSalaryAdvanceName(clean)
                ? row.DestinationId == SalaryAdvanceDestinationId
                : string.Equals(row.Name, clean, StringComparison.OrdinalIgnoreCase));
        if (existing is not null && existing.DestinationId == EmployeeWagesDestinationId)
        {
            throw new CashExpenseException("رواتب الموظفين تُدفع من شاشة «الرواتب والمستحقات» وليست وجهة نفقة.", StatusCodes.Status400BadRequest);
        }

        if (existing is not null && existing.DestinationId == SupplierPaymentDestinationId)
        {
            throw new CashExpenseException("«دفع تاجر» تُسجَّل من شاشة دفع التجار وليست وجهة نفقة.", StatusCodes.Status400BadRequest);
        }

        if (existing is not null)
        {
            if (!existing.IsActive)
            {
                await using var revive = new SqlCommand(
                    "UPDATE dbo.CashExpenseDestinations SET IsActive = 1, UpdatedAt = SYSUTCDATETIME() WHERE DestinationID = @id;",
                    local);
                revive.Parameters.AddWithValue("@id", existing.DestinationId);
                await revive.ExecuteNonQueryAsync(cancellationToken);
            }

            await TrySyncDestinationsAsync(local, cancellationToken);
            return new { destinationId = existing.DestinationId, name = existing.Name, isDefault = existing.IsDefault, duplicate = true };
        }

        var id = Guid.NewGuid();
        await using (var insert = new SqlCommand(
            """
            INSERT INTO dbo.CashExpenseDestinations (DestinationID, Name, IsDefault, SortOrder, IsActive, CreatedAt, UpdatedAt)
            VALUES (@id, @name, 0, COALESCE((SELECT MAX(SortOrder) FROM dbo.CashExpenseDestinations), 0) + 10, 1, SYSUTCDATETIME(), SYSUTCDATETIME());
            """,
            local))
        {
            insert.Parameters.AddWithValue("@id", id);
            insert.Parameters.AddWithValue("@name", clean);
            await insert.ExecuteNonQueryAsync(cancellationToken);
        }

        // تعميم فوري على المركز إن أمكن؛ وإلا في المزامنة التالية.
        await TrySyncDestinationsAsync(local, cancellationToken);
        return new { destinationId = id, name = clean, isDefault = false, duplicate = false };
    }

    public async Task<object> AddExpenseAsync(
        PosDeviceContext actor,
        Guid requestId,
        Guid destinationId,
        decimal? amount,
        string? note,
        bool seeSalaryAdvance,
        Guid? beneficiaryId,
        CancellationToken cancellationToken)
    {
        if (!seeSalaryAdvance && destinationId == SalaryAdvanceDestinationId)
        {
            throw new CashExpenseException(SalaryAdvanceForbidden, StatusCodes.Status403Forbidden);
        }

        if (requestId == Guid.Empty)
        {
            throw new CashExpenseException("أعد فتح شاشة النفقات وحاول مرة أخرى.", StatusCodes.Status400BadRequest);
        }

        var problem = CheckAmount(amount);
        if (problem is not null)
        {
            throw new CashExpenseException(problem, StatusCodes.Status400BadRequest);
        }

        await using var local = await OpenLocalAsync(cancellationToken);
        await RequireReadyAsync(local, cancellationToken);

        // نفس الطلب مرتين (نقرتان أو إعادة إرسال) لا يخصم مرتين.
        await using (var check = new SqlCommand("SELECT Amount FROM dbo.CashExpenses WHERE ExpenseID = @id;", local))
        {
            check.Parameters.AddWithValue("@id", requestId);
            if (await check.ExecuteScalarAsync(cancellationToken) is decimal saved)
            {
                if (saved != amount!.Value)
                {
                    throw new CashExpenseException("رقم الطلب مستخدم لنفقة أخرى. أعد فتح الشاشة.", StatusCodes.Status409Conflict);
                }

                return new { expenseId = requestId, duplicate = true, message = "النفقة محفوظة مسبقاً." };
            }
        }

        var destination = (await ReadDestinationsAsync(local, cancellationToken))
            .FirstOrDefault(row => row.DestinationId == destinationId && row.IsActive && !HasOwnScreen(row.DestinationId))
            ?? throw new CashExpenseException("اختر وجهة الإنفاق.", StatusCodes.Status400BadRequest);
        // سلفة أو مكافأة أو عمل إضافي: لموظف بعينه، حتى تُعرف لمن هي وتدخل حسابه. لا أحد يصرفها لنفسه.
        var named = await HasBeneficiaryColumnAsync(local, cancellationToken);
        CashExpenseEmployee? beneficiary = null;
        if (named && NeedsBeneficiary(destinationId))
        {
            if (beneficiaryId == actor.UserId)
            {
                throw new CashExpenseException($"لا تصرف «{destination.Name}» لنفسك. يصرفها لك مسؤول آخر.", StatusCodes.Status403Forbidden);
            }

            beneficiary = (await ReadEmployeesAsync(local, actor.UserId, cancellationToken)).FirstOrDefault(row => row.EmployeeId == beneficiaryId)
                ?? throw new CashExpenseException($"اختر الموظف الذي تُصرف له «{destination.Name}».", StatusCodes.Status400BadRequest);
        }

        var session = await sessions.EnsureOpenAsync(actor, cancellationToken);

        await using (var insert = new SqlCommand(
            $"""
            INSERT INTO dbo.CashExpenses
            (
                ExpenseID, BusinessID, BranchID, POSStationID, DeviceID, CashSessionID, DestinationID, DestinationName,
                Amount, Note, UserID, UserName, SpentAt, RelayedAt{(beneficiary is null ? "" : ", BeneficiaryID, BeneficiaryName")}
            )
            VALUES
            (
                @id, @business, @branch, @station, @device, @session, @destination, @destinationName,
                @amount, @note, @user, @userName, SYSUTCDATETIME(), CASE WHEN @direct = 1 THEN SYSUTCDATETIME() END{(beneficiary is null ? "" : ", @beneficiary, @beneficiaryName")}
            );
            """,
            local))
        {
            if (beneficiary is not null)
            {
                insert.Parameters.AddWithValue("@beneficiary", beneficiary.EmployeeId);
                insert.Parameters.AddWithValue("@beneficiaryName", Trim(beneficiary.Name, 150));
            }

            // الجهاز التابع بلا قاعدة: النفقة كُتبت على المركز نفسه، فهي مُرحَّلة.
            insert.Parameters.AddWithValue("@direct", XtraPOS.Api.CentralHost.CentralFollowerRoute.Current is not null);
            insert.Parameters.AddWithValue("@id", requestId);
            insert.Parameters.AddWithValue("@business", actor.BusinessId);
            insert.Parameters.AddWithValue("@branch", actor.BranchId);
            insert.Parameters.AddWithValue("@station", actor.StationId);
            insert.Parameters.AddWithValue("@device", actor.DeviceId);
            insert.Parameters.AddWithValue("@session", session.CashSessionId);
            insert.Parameters.AddWithValue("@destination", destination.DestinationId);
            insert.Parameters.AddWithValue("@destinationName", destination.Name);
            AddMoney(insert, "@amount", amount!.Value);
            insert.Parameters.AddWithValue("@note", (object?)CleanNote(note) ?? DBNull.Value);
            insert.Parameters.AddWithValue("@user", actor.UserId);
            insert.Parameters.AddWithValue("@userName", Trim(string.IsNullOrWhiteSpace(actor.DisplayName) ? "—" : actor.DisplayName.Trim(), 150));
            try
            {
                await insert.ExecuteNonQueryAsync(cancellationToken);
            }
            catch (SqlException exception) when (exception.Number is 2601 or 2627)
            {
                return new { expenseId = requestId, duplicate = true, message = "النفقة محفوظة مسبقاً." };
            }
        }

        await TryRelayAsync(local, cancellationToken);
        return new
        {
            expenseId = requestId,
            duplicate = false,
            message = beneficiary is null ? "تم تسجيل النفقة وخُصم المبلغ من الجرار." : $"تم التسجيل على حساب {beneficiary.Name} وخُصم المبلغ من الجرار.",
        };
    }

    /// <summary>من عامل المزامنة: تعميم الوجهات وترحيل النفقات غير المرحّلة. لا يرمي عند غياب المركز.</summary>
    public async Task SynchronizeAsync(CancellationToken cancellationToken)
    {
        await using var local = await OpenLocalAsync(cancellationToken);
        if (!await LocalReadyAsync(local, cancellationToken))
        {
            return;
        }

        await TrySyncDestinationsAsync(local, cancellationToken);
        await TryRelayAsync(local, cancellationToken);
        await TryPullReversalsAsync(local, cancellationToken);
    }

    public static string? CheckAmount(decimal? amount)
    {
        if (amount is null || amount.Value <= 0m)
        {
            return "أدخل مبلغ النفقة.";
        }

        if (amount.Value > 1_000_000m)
        {
            return "المبلغ كبير جداً. تحقق منه.";
        }

        if (decimal.Round(amount.Value, 2) != amount.Value)
        {
            return "المبلغ لا يتجاوز منزلتين عشريتين.";
        }

        return null;
    }

    public static string CleanName(string? name)
    {
        var text = string.Join(' ', (name ?? "").Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        return Trim(text, MaxNameLength);
    }

    /// <summary>
    /// اسم عام للسلفة بأي كتابة («سلفة»، «سلفه علي الراتب»): يعود للوجهة الثابتة بدل وجهة ثانية بنفس المعنى.
    /// اسم فيه كلمة أخرى («سلفة محمد») يبقى وجهة مستقلة.
    /// </summary>
    public static bool IsSalaryAdvanceName(string name)
    {
        var words = name.Replace('ة', 'ه').Replace('ى', 'ي').Split(' ', StringSplitOptions.RemoveEmptyEntries)
            .Select(word => word is "السلفه" or "السلف" ? word[2..] : word)
            .ToArray();
        return words.Any(word => word is "سلفه" or "سلف") && words.All(word => SalaryAdvanceWords.Contains(word));
    }

    public static string? CleanNote(string? note)
    {
        var text = (note ?? "").Trim();
        return text.Length == 0 ? null : Trim(text, MaxNoteLength);
    }

    private static string Trim(string text, int max) => text.Length > max ? text[..max] : text;

    // ---------------------------------------------------------------- central

    private async Task TrySyncDestinationsAsync(SqlConnection local, CancellationToken cancellationToken)
    {
        await using var central = await OpenCentralAsync(cancellationToken);
        if (central is null)
        {
            return;
        }

        try
        {
            if (!await LocalReadyAsync(central, cancellationToken))
            {
                return;
            }

            var mine = await ReadDestinationsAsync(local, cancellationToken);
            var theirs = await ReadDestinationsAsync(central, cancellationToken);
            foreach (var row in theirs)
            {
                var match = mine.FirstOrDefault(item => item.DestinationId == row.DestinationId);
                if (match is null || match.UpdatedAt < row.UpdatedAt)
                {
                    await UpsertDestinationAsync(local, row, cancellationToken);
                }
            }

            foreach (var row in mine)
            {
                var match = theirs.FirstOrDefault(item => item.DestinationId == row.DestinationId);
                if (match is null || match.UpdatedAt < row.UpdatedAt)
                {
                    await UpsertDestinationAsync(central, row, cancellationToken);
                }
            }
        }
        catch (SqlException)
        {
            // المركز غير متاح أو غير محدّث: يُعاد في المزامنة التالية.
        }
    }

    private async Task TryRelayAsync(SqlConnection local, CancellationToken cancellationToken)
    {
        await using var central = await OpenCentralAsync(cancellationToken);
        if (central is null)
        {
            return;
        }

        try
        {
            if (!await LocalReadyAsync(central, cancellationToken))
            {
                return;
            }

            var pending = new List<Guid>();
            await using (var read = new SqlCommand(
                "SELECT TOP (200) ExpenseID FROM dbo.CashExpenses WHERE RelayedAt IS NULL ORDER BY SpentAt;",
                local))
            await using (var reader = await read.ExecuteReaderAsync(cancellationToken))
            {
                while (await reader.ReadAsync(cancellationToken))
                {
                    pending.Add(reader.GetGuid(0));
                }
            }

            var centralReversals = await HasReversalColumnAsync(central, cancellationToken);
            var centralNames = await HasBeneficiaryColumnAsync(central, cancellationToken);
            foreach (var id in pending)
            {
                if (!await CopyExpenseAsync(local, central, id, centralReversals, centralNames, cancellationToken))
                {
                    // قيد عكس أو صرف لموظف، والمركز لم يُحدَّث بعد: يبقى غير مُرحَّل حتى تحديث المركز.
                    continue;
                }

                await using var mark = new SqlCommand("UPDATE dbo.CashExpenses SET RelayedAt = SYSUTCDATETIME() WHERE ExpenseID = @id;", local);
                mark.Parameters.AddWithValue("@id", id);
                await mark.ExecuteNonQueryAsync(cancellationToken);
            }
        }
        catch (SqlException)
        {
            // RelayedAt يبقى فارغاً فتُعاد المحاولة لاحقاً.
        }
    }

    internal const string CopyColumns =
        "ExpenseID, BusinessID, BranchID, POSStationID, DeviceID, CashSessionID, DestinationID, DestinationName, Amount, Note, UserID, UserName, SpentAt";

    /// <summary>ينسخ النفقة للمركز إن لم تكن فيه. false = قيد عكس أو صرف لموظف والمركز بلا عموده (لا يُعلَّم مُرحَّلاً).</summary>
    private static async Task<bool> CopyExpenseAsync(SqlConnection local, SqlConnection central, Guid id, bool centralReversals, bool centralNames, CancellationToken cancellationToken)
    {
        var localReversals = await HasReversalColumnAsync(local, cancellationToken);
        var columns = localReversals ? CopyColumns + ", ReversalOfExpenseID" : CopyColumns;
        if (await HasBeneficiaryColumnAsync(local, cancellationToken)) columns += ", BeneficiaryID, BeneficiaryName";
        var values = new Dictionary<string, object?>();
        await using (var read = new SqlCommand($"SELECT {columns} FROM dbo.CashExpenses WHERE ExpenseID = @id;", local))
        {
            read.Parameters.AddWithValue("@id", id);
            await using var reader = await read.ExecuteReaderAsync(cancellationToken);
            if (!await reader.ReadAsync(cancellationToken))
            {
                return true;
            }

            for (var index = 0; index < reader.FieldCount; index++)
            {
                values[reader.GetName(index)] = reader.IsDBNull(index) ? null : reader.GetValue(index);
            }
        }

        if (values.TryGetValue("ReversalOfExpenseID", out var reversalOf) && !centralReversals)
        {
            if (reversalOf is not null)
            {
                return false;
            }

            values.Remove("ReversalOfExpenseID");
        }

        if (values.TryGetValue("BeneficiaryID", out var beneficiary) && !centralNames)
        {
            if (beneficiary is not null) return false;
            values.Remove("BeneficiaryID");
            values.Remove("BeneficiaryName");
        }

        var names = values.Keys.ToArray();
        await using var write = new SqlCommand(
            $"""
            IF NOT EXISTS (SELECT 1 FROM dbo.CashExpenses WHERE ExpenseID = @ExpenseID)
                INSERT INTO dbo.CashExpenses ({string.Join(", ", names)}, RelayedAt)
                VALUES ({string.Join(", ", names.Select(name => "@" + name))}, SYSUTCDATETIME());
            """,
            central);
        foreach (var name in names)
        {
            if (name == "Amount")
            {
                AddMoney(write, "@Amount", (decimal)values[name]!);
            }
            else
            {
                write.Parameters.AddWithValue("@" + name, values[name] ?? DBNull.Value);
            }
        }

        try
        {
            await write.ExecuteNonQueryAsync(cancellationToken);
        }
        catch (SqlException exception) when (exception.Number is 2601 or 2627)
        {
            // نفس النفقة عُكست على المركز وهنا قبل المزامنة: يبقى عكس المركز، ولا يتوقف الترحيل.
        }

        return true;
    }

    internal static async Task<bool> HasBeneficiaryColumnAsync(SqlConnection connection, CancellationToken cancellationToken)
    {
        await using var command = new SqlCommand("SELECT COL_LENGTH(N'dbo.CashExpenses', N'BeneficiaryID');", connection);
        return await command.ExecuteScalarAsync(cancellationToken) is not null and not DBNull;
    }

    /// <summary>من تُصرف لهم سلفة أو مكافأة: الحسابات الفعّالة عدا من يسجّل.</summary>
    private static async Task<List<CashExpenseEmployee>> ReadEmployeesAsync(SqlConnection connection, Guid recorder, CancellationToken cancellationToken)
    {
        var rows = new List<CashExpenseEmployee>();
        await using var command = new SqlCommand("SELECT UserID, DisplayName FROM dbo.Users WHERE IsActive = 1 AND UserID <> @recorder ORDER BY DisplayName;", connection);
        command.Parameters.AddWithValue("@recorder", recorder);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken)) rows.Add(new(reader.GetGuid(0), reader.GetString(1)));
        return rows;
    }

    internal static async Task<bool> HasReversalColumnAsync(SqlConnection connection, CancellationToken cancellationToken)
    {
        await using var command = new SqlCommand("SELECT COL_LENGTH(N'dbo.CashExpenses', N'ReversalOfExpenseID');", connection);
        return await command.ExecuteScalarAsync(cancellationToken) is not null and not DBNull;
    }

    /// <summary>
    /// قيد العكس يُسجَّل على المركز حين تُعكس نفقة فرع آخر من «التدقيق والمراجعة». الفرع صاحب النفقة يسحبه هنا
    /// فيرتفع المتوقع في جراره (على الجلسة المفتوحة لنفس الجهاز، وإلا جلسة النفقة الأصلية).
    /// </summary>
    private async Task TryPullReversalsAsync(SqlConnection local, CancellationToken cancellationToken)
    {
        if (XtraPOS.Api.CentralHost.CentralFollowerRoute.Current is not null || !await HasReversalColumnAsync(local, cancellationToken))
        {
            return;
        }

        await using var central = await OpenCentralAsync(cancellationToken);
        if (central is null)
        {
            return;
        }

        try
        {
            if (!await LocalReadyAsync(central, cancellationToken) || !await HasReversalColumnAsync(central, cancellationToken))
            {
                return;
            }

            var rows = new List<Dictionary<string, object?>>();
            await using (var read = new SqlCommand(
                $"""
                SELECT TOP (500) {CopyColumns}, ReversalOfExpenseID
                FROM dbo.CashExpenses
                WHERE ReversalOfExpenseID IS NOT NULL AND SpentAt >= DATEADD(DAY, -90, SYSUTCDATETIME())
                ORDER BY SpentAt DESC;
                """,
                central))
            await using (var reader = await read.ExecuteReaderAsync(cancellationToken))
            {
                while (await reader.ReadAsync(cancellationToken))
                {
                    var row = new Dictionary<string, object?>();
                    for (var index = 0; index < reader.FieldCount; index++)
                    {
                        row[reader.GetName(index)] = reader.IsDBNull(index) ? null : reader.GetValue(index);
                    }

                    rows.Add(row);
                }
            }

            foreach (var row in rows)
            {
                await using (var check = new SqlCommand(
                    """
                    SELECT CASE
                        WHEN EXISTS (SELECT 1 FROM dbo.CashExpenses WHERE ExpenseID = @id OR ReversalOfExpenseID = @original) THEN 0
                        WHEN EXISTS (SELECT 1 FROM dbo.CashExpenses WHERE ExpenseID = @original) THEN 1
                        ELSE 0 END;
                    """,
                    local))
                {
                    check.Parameters.AddWithValue("@id", row["ExpenseID"]!);
                    check.Parameters.AddWithValue("@original", row["ReversalOfExpenseID"]!);
                    if (Convert.ToInt32(await check.ExecuteScalarAsync(cancellationToken), CultureInfo.InvariantCulture) != 1)
                    {
                        continue;
                    }
                }

                row["CashSessionID"] = await TargetSessionAsync(local, (Guid)row["BranchID"]!, (Guid)row["DeviceID"]!, row["CashSessionID"] as Guid?, cancellationToken);
                await InsertCopyAsync(local, row, relayed: true, cancellationToken);
            }
        }
        catch (SqlException)
        {
            // يُعاد في المزامنة التالية.
        }
    }

    /// <summary>جلسة الجرار التي يُضاف إليها قيد العكس: المفتوحة الآن لنفس الجهاز، وإلا جلسة النفقة الأصلية.</summary>
    internal static async Task<Guid?> TargetSessionAsync(SqlConnection connection, Guid branchId, Guid deviceId, Guid? fallback, CancellationToken cancellationToken)
    {
        await using var command = new SqlCommand(
            """
            IF OBJECT_ID(N'dbo.POSCashSessions', N'U') IS NOT NULL
                SELECT TOP (1) CashSessionID FROM dbo.POSCashSessions
                WHERE BranchID = @branch AND DeviceID = @device AND Status = N'Open'
                ORDER BY OpenedAt DESC;
            """,
            connection);
        command.Parameters.AddWithValue("@branch", branchId);
        command.Parameters.AddWithValue("@device", deviceId);
        return await command.ExecuteScalarAsync(cancellationToken) is Guid open ? open : fallback;
    }

    /// <summary>يدرج صف نفقة كما هو (أسماء الأعمدة مفاتيح القاموس). موجود مسبقاً = لا شيء.</summary>
    internal static async Task InsertCopyAsync(SqlConnection connection, IReadOnlyDictionary<string, object?> row, bool relayed, CancellationToken cancellationToken)
    {
        var names = row.Keys.ToArray();
        await using var insert = new SqlCommand(
            $"""
            INSERT INTO dbo.CashExpenses ({string.Join(", ", names)}, RelayedAt)
            VALUES ({string.Join(", ", names.Select(name => "@" + name))}, {(relayed ? "SYSUTCDATETIME()" : "NULL")});
            """,
            connection);
        foreach (var name in names)
        {
            if (name == "Amount")
            {
                AddMoney(insert, "@Amount", (decimal)row[name]!);
            }
            else
            {
                insert.Parameters.AddWithValue("@" + name, row[name] ?? DBNull.Value);
            }
        }

        try
        {
            await insert.ExecuteNonQueryAsync(cancellationToken);
        }
        catch (SqlException exception) when (exception.Number is 2601 or 2627)
        {
            // موجود مسبقاً.
        }
    }

    private static async Task UpsertDestinationAsync(SqlConnection connection, DestinationRow row, CancellationToken cancellationToken)
    {
        await using var command = new SqlCommand(
            """
            IF EXISTS (SELECT 1 FROM dbo.CashExpenseDestinations WHERE DestinationID = @id)
                UPDATE dbo.CashExpenseDestinations
                SET Name = @name, IsDefault = @default, SortOrder = @sort, IsActive = @active, UpdatedAt = @at
                WHERE DestinationID = @id;
            ELSE IF NOT EXISTS (SELECT 1 FROM dbo.CashExpenseDestinations WHERE Name = @name)
                INSERT INTO dbo.CashExpenseDestinations (DestinationID, Name, IsDefault, SortOrder, IsActive, LegacySerial, CreatedAt, UpdatedAt)
                VALUES (@id, @name, @default, @sort, @active, @legacy, SYSUTCDATETIME(), @at);
            """,
            connection);
        command.Parameters.AddWithValue("@id", row.DestinationId);
        command.Parameters.AddWithValue("@name", row.Name);
        command.Parameters.AddWithValue("@default", row.IsDefault);
        command.Parameters.AddWithValue("@sort", row.SortOrder);
        command.Parameters.AddWithValue("@active", row.IsActive);
        command.Parameters.AddWithValue("@legacy", (object?)row.LegacySerial ?? DBNull.Value);
        command.Parameters.Add("@at", System.Data.SqlDbType.DateTime2).Value = row.UpdatedAt;
        try
        {
            await command.ExecuteNonQueryAsync(cancellationToken);
        }
        catch (SqlException exception) when (exception.Number is 2601 or 2627)
        {
            // نفس الاسم بمعرّف آخر (أُضيف في فرعين قبل المزامنة): يبقى الموجود.
        }
    }

    // ---------------------------------------------------------------- reads

    internal static async Task<List<DestinationRow>> ReadDestinationsAsync(SqlConnection connection, CancellationToken cancellationToken)
    {
        var rows = new List<DestinationRow>();
        await using var command = new SqlCommand(
            """
            SELECT DestinationID, Name, IsDefault, SortOrder, IsActive, LegacySerial, UpdatedAt
            FROM dbo.CashExpenseDestinations
            ORDER BY SortOrder, Name;
            """,
            connection);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            rows.Add(new DestinationRow(
                reader.GetGuid(0),
                reader.GetString(1),
                reader.GetBoolean(2),
                reader.GetInt32(3),
                reader.GetBoolean(4),
                reader.IsDBNull(5) ? null : reader.GetInt32(5),
                reader.GetDateTime(6)));
        }

        return rows;
    }

    private static async Task<IReadOnlyList<object>> ReadSessionExpensesAsync(SqlConnection connection, Guid sessionId, bool seeSalaryAdvance, CancellationToken cancellationToken)
    {
        var rows = new List<object>();
        var named = await HasBeneficiaryColumnAsync(connection, cancellationToken);
        await using var command = new SqlCommand(
            $"""
            SELECT TOP (50) ExpenseID, DestinationName, Amount, Note, UserName, SpentAt, {(named ? "BeneficiaryName" : "CAST(NULL AS nvarchar(150))")}
            FROM dbo.CashExpenses
            WHERE CashSessionID = @session AND DestinationID NOT IN (@supplierPayment, @wages)
              AND (@seeSalaryAdvance = 1 OR DestinationID <> @salaryAdvance)
            ORDER BY SpentAt DESC;
            """,
            connection);
        command.Parameters.AddWithValue("@session", sessionId);
        // دفعات التجار النقدية ومستحقات الموظفين تخرج من الجرار ولها شاشاتها، فلا تظهر في قائمة نفقات الجرار.
        command.Parameters.AddWithValue("@wages", EmployeeWagesDestinationId);
        command.Parameters.AddWithValue("@supplierPayment", SupplierPaymentDestinationId);
        command.Parameters.AddWithValue("@seeSalaryAdvance", seeSalaryAdvance);
        command.Parameters.AddWithValue("@salaryAdvance", SalaryAdvanceDestinationId);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            rows.Add(new
            {
                expenseId = reader.GetGuid(0),
                destination = reader.GetString(1),
                amount = reader.GetDecimal(2),
                note = reader.IsDBNull(3) ? null : reader.GetString(3),
                userName = reader.GetString(4),
                employeeName = reader.IsDBNull(6) ? null : reader.GetString(6),
                spentAt = DateTime.SpecifyKind(reader.GetDateTime(5), DateTimeKind.Utc).ToString("O", CultureInfo.InvariantCulture),
            });
        }

        return rows;
    }

    internal static async Task<bool> LocalReadyAsync(SqlConnection connection, CancellationToken cancellationToken)
    {
        await using var command = new SqlCommand(
            "SELECT CASE WHEN OBJECT_ID(N'dbo.CashExpenses', N'U') IS NOT NULL AND OBJECT_ID(N'dbo.CashExpenseDestinations', N'U') IS NOT NULL THEN 1 ELSE 0 END;",
            connection);
        return Convert.ToInt32(await command.ExecuteScalarAsync(cancellationToken), CultureInfo.InvariantCulture) == 1;
    }

    private static async Task RequireReadyAsync(SqlConnection local, CancellationToken cancellationToken)
    {
        if (!await LocalReadyAsync(local, cancellationToken))
        {
            throw new CashExpenseException("حدّث قاعدة البيانات أولاً (النفقات غير مفعّلة بعد).", StatusCodes.Status409Conflict);
        }
    }

    internal async Task<SqlConnection> OpenLocalAsync(CancellationToken cancellationToken)
    {
        var connection = new SqlConnection(connections.CreateBranchConnectionString());
        await connection.OpenAsync(cancellationToken);
        return connection;
    }

    internal async Task<SqlConnection?> OpenCentralAsync(CancellationToken cancellationToken)
    {
        // المركز منقطع (CentralReachability): لا انتظار؛ الشاشة تعمل من بيانات الفرع.
        if (XtraPOS.Api.Sync.CentralReachability.IsOffline) return null;
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(CentralTimeout);
        try
        {
            var settings = await endpoints.ReadSettingsAsync(DatabaseRole.Central, timeout.Token);
            if (settings is null)
            {
                return null;
            }

            var builder = new SqlConnectionStringBuilder(settings.BuildConnectionString(settings.DatabaseName))
            {
                ConnectTimeout = XtraPOS.Api.Sync.CentralReachability.ConnectTimeout((int)CentralTimeout.TotalSeconds),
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
                return null;
            }
        }
        catch (Exception)
        {
            return null;
        }
    }

    internal static void AddMoney(SqlCommand command, string name, decimal value)
    {
        var parameter = command.Parameters.Add(name, System.Data.SqlDbType.Decimal);
        parameter.Precision = 19;
        parameter.Scale = 4;
        parameter.Value = value;
    }

    internal sealed record DestinationRow(
        Guid DestinationId,
        string Name,
        bool IsDefault,
        int SortOrder,
        bool IsActive,
        int? LegacySerial,
        DateTime UpdatedAt);
}
