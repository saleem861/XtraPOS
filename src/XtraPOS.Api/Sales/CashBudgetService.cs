using System.Globalization;
using Microsoft.Data.SqlClient;
using XtraPOS.Api.Data;
using XtraPOS.Api.Security;
using XtraPOS.Api.Sync;

namespace XtraPOS.Api.Sales;

public sealed class CashBudgetException(string message, int statusCode) : Exception(message)
{
    public int StatusCode { get; } = statusCode;
}

/// <summary>
/// الميزانية (توريد المال من الجرار إلى وجهة مثل البنك) — بديل BudgetsFormArabic / BudgetDestinationsFormArabic /
/// BudgetsApprovingFormArabic في النظام القديم.
/// - الميزانية محلية: تُحفظ في CashBudgets مع جلسة النقد فتُطرح من المتوقع فوراً، ثم تُنسخ للمركز (RelayedAt).
/// - التدقيق (Approved في القديم): المدير يعتمد السطر مرة واحدة؛ يُعاد نسخه للمركز بحالة الاعتماد.
/// - وجهات الميزانية بيانات رئيسية: الجديدة تُرفع للمركز وكل الفروع تسحبها (نفس DestinationID في كل القواعد).
/// </summary>
public sealed class CashBudgetService(SqlConnectionFactory connections, SyncEndpointStore endpoints, CashSessionService sessions)
{
    private static readonly TimeSpan CentralTimeout = TimeSpan.FromSeconds(5);
    public const int MaxNameLength = 100;
    public const int MaxNoteLength = 300;

    public async Task<object> ScreenAsync(PosDeviceContext actor, bool canApprove, bool canAddDestination, CancellationToken cancellationToken)
    {
        await using var local = await OpenLocalAsync(cancellationToken);
        await RequireReadyAsync(local, cancellationToken);
        var destinations = await ReadDestinationsAsync(local, cancellationToken);
        var recent = await ReadRecentBudgetsAsync(local, actor.StationId, cancellationToken);
        return new
        {
            destinations = destinations.Where(row => row.IsActive).Select(row => new { row.DestinationId, row.Name, row.IsDefault }),
            budgets = recent,
            canApprove,
            canAddDestination,
        };
    }

    /// <summary>تدقيق ميزانية (اعتماد المدير). مرة واحدة ولا تراجع؛ يُعاد نسخ السطر للمركز.</summary>
    public async Task<object> ApproveAsync(PosDeviceContext actor, Guid budgetId, CancellationToken cancellationToken)
    {
        await using var local = await OpenLocalAsync(cancellationToken);
        await RequireReadyAsync(local, cancellationToken);
        await using (var update = new SqlCommand(
            """
            UPDATE dbo.CashBudgets
            SET Approved = 1, ApprovedByUserID = @user, ApprovedByName = @userName, ApprovedAt = SYSUTCDATETIME(), RelayedAt = CASE WHEN @direct = 1 THEN SYSUTCDATETIME() END
            WHERE BudgetID = @id AND Approved = 0 AND POSStationID = @station;
            SELECT @@ROWCOUNT;
            """,
            local))
        {
            update.Parameters.AddWithValue("@id", budgetId);
            update.Parameters.AddWithValue("@station", actor.StationId);
            update.Parameters.AddWithValue("@user", actor.UserId);
            update.Parameters.AddWithValue("@direct", XtraPOS.Api.CentralHost.CentralFollowerRoute.Current is not null);
            update.Parameters.AddWithValue("@userName", Trim(string.IsNullOrWhiteSpace(actor.DisplayName) ? "—" : actor.DisplayName.Trim(), 150));
            var changed = Convert.ToInt32(await update.ExecuteScalarAsync(cancellationToken), CultureInfo.InvariantCulture);
            if (changed == 0)
            {
                await using var check = new SqlCommand("SELECT Approved FROM dbo.CashBudgets WHERE BudgetID = @id AND POSStationID = @station;", local);
                check.Parameters.AddWithValue("@id", budgetId);
                check.Parameters.AddWithValue("@station", actor.StationId);
                if (await check.ExecuteScalarAsync(cancellationToken) is not bool)
                {
                    throw new CashBudgetException("الميزانية غير موجودة على هذه النقطة.", StatusCodes.Status404NotFound);
                }

                return new { budgetId, approved = true, duplicate = true, message = "الميزانية مدققة مسبقاً." };
            }
        }

        await TryRelayAsync(local, cancellationToken);
        return new { budgetId, approved = true, duplicate = false, message = "تم تدقيق الميزانية." };
    }

    public async Task<object> AddDestinationAsync(string? name, CancellationToken cancellationToken)
    {
        var clean = CleanName(name);
        if (clean.Length == 0)
        {
            throw new CashBudgetException("اكتب اسم وجهة الميزانية.", StatusCodes.Status400BadRequest);
        }

        await using var local = await OpenLocalAsync(cancellationToken);
        await RequireReadyAsync(local, cancellationToken);
        var existing = (await ReadDestinationsAsync(local, cancellationToken))
            .FirstOrDefault(row => string.Equals(row.Name, clean, StringComparison.OrdinalIgnoreCase));
        if (existing is not null)
        {
            if (!existing.IsActive)
            {
                await using var revive = new SqlCommand(
                    "UPDATE dbo.CashBudgetDestinations SET IsActive = 1, UpdatedAt = SYSUTCDATETIME() WHERE DestinationID = @id;",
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
            INSERT INTO dbo.CashBudgetDestinations (DestinationID, Name, IsDefault, SortOrder, IsActive, CreatedAt, UpdatedAt)
            VALUES (@id, @name, 0, COALESCE((SELECT MAX(SortOrder) FROM dbo.CashBudgetDestinations), 0) + 10, 1, SYSUTCDATETIME(), SYSUTCDATETIME());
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

    public async Task<object> AddBudgetAsync(
        PosDeviceContext actor,
        Guid requestId,
        Guid destinationId,
        decimal? amount,
        string? note,
        CancellationToken cancellationToken,
        decimal? receiptsAmount = null)
    {
        if (requestId == Guid.Empty)
        {
            throw new CashBudgetException("أعد فتح شاشة الميزانية وحاول مرة أخرى.", StatusCodes.Status400BadRequest);
        }

        // «نقد ووصولات»: amount = النقد، receiptsAmount = الوصولات. المحفوظ Amount = المجموع.
        var receipts = receiptsAmount ?? 0m;
        if (receipts < 0m || (amount ?? 0m) < 0m)
        {
            throw new CashBudgetException("المبلغ لا يكون أقل من صفر.", StatusCodes.Status400BadRequest);
        }

        if (decimal.Round(receipts, 2) != receipts)
        {
            throw new CashBudgetException("المبلغ لا يتجاوز منزلتين عشريتين.", StatusCodes.Status400BadRequest);
        }

        var total = receiptsAmount is null ? amount : (amount ?? 0m) + receipts;
        var problem = CheckAmount(total);
        if (problem is not null)
        {
            throw new CashBudgetException(problem, StatusCodes.Status400BadRequest);
        }

        await using var local = await OpenLocalAsync(cancellationToken);
        await RequireReadyAsync(local, cancellationToken);

        // نفس الطلب مرتين (نقرتان أو إعادة إرسال) لا يخصم مرتين.
        await using (var check = new SqlCommand("SELECT Amount FROM dbo.CashBudgets WHERE BudgetID = @id;", local))
        {
            check.Parameters.AddWithValue("@id", requestId);
            if (await check.ExecuteScalarAsync(cancellationToken) is decimal saved)
            {
                if (saved != total!.Value)
                {
                    throw new CashBudgetException("رقم الطلب مستخدم لميزانية أخرى. أعد فتح الشاشة.", StatusCodes.Status409Conflict);
                }

                return new { budgetId = requestId, duplicate = true, message = "الميزانية محفوظة مسبقاً." };
            }
        }

        var destination = (await ReadDestinationsAsync(local, cancellationToken))
            .FirstOrDefault(row => row.DestinationId == destinationId && row.IsActive)
            ?? throw new CashBudgetException("اختر وجهة الميزانية.", StatusCodes.Status400BadRequest);
        var session = await sessions.EnsureOpenAsync(actor, cancellationToken);
        var hasReceipts = await CashReceipts.HasColumnAsync(local, "CashBudgets", cancellationToken);
        if (receipts != 0m && !hasReceipts)
        {
            throw new CashBudgetException("حدّث قاعدة البيانات أولاً (خانة الوصولات غير مفعّلة بعد).", StatusCodes.Status409Conflict);
        }

        await using (var insert = new SqlCommand(
            $"""
            INSERT INTO dbo.CashBudgets
            (
                BudgetID, BusinessID, BranchID, POSStationID, DeviceID, CashSessionID, DestinationID, DestinationName,
                Amount, Note, UserID, UserName, PaidAt, RelayedAt{(hasReceipts ? ", ReceiptsAmount" : "")}
            )
            VALUES
            (
                @id, @business, @branch, @station, @device, @session, @destination, @destinationName,
                @amount, @note, @user, @userName, SYSUTCDATETIME(), CASE WHEN @direct = 1 THEN SYSUTCDATETIME() END{(hasReceipts ? ", @receipts" : "")}
            );
            """,
            local))
        {
            // الجهاز التابع بلا قاعدة: الميزانية كُتبت على المركز نفسه، فهي مُرحَّلة.
            insert.Parameters.AddWithValue("@direct", XtraPOS.Api.CentralHost.CentralFollowerRoute.Current is not null);
            insert.Parameters.AddWithValue("@id", requestId);
            insert.Parameters.AddWithValue("@business", actor.BusinessId);
            insert.Parameters.AddWithValue("@branch", actor.BranchId);
            insert.Parameters.AddWithValue("@station", actor.StationId);
            insert.Parameters.AddWithValue("@device", actor.DeviceId);
            insert.Parameters.AddWithValue("@session", session.CashSessionId);
            insert.Parameters.AddWithValue("@destination", destination.DestinationId);
            insert.Parameters.AddWithValue("@destinationName", destination.Name);
            AddMoney(insert, "@amount", total!.Value);
            AddMoney(insert, "@receipts", receipts);
            insert.Parameters.AddWithValue("@note", (object?)CleanNote(note) ?? DBNull.Value);
            insert.Parameters.AddWithValue("@user", actor.UserId);
            insert.Parameters.AddWithValue("@userName", Trim(string.IsNullOrWhiteSpace(actor.DisplayName) ? "—" : actor.DisplayName.Trim(), 150));
            try
            {
                await insert.ExecuteNonQueryAsync(cancellationToken);
            }
            catch (SqlException exception) when (exception.Number is 2601 or 2627)
            {
                return new { budgetId = requestId, duplicate = true, message = "الميزانية محفوظة مسبقاً." };
            }
        }

        await TryRelayAsync(local, cancellationToken);
        return new { budgetId = requestId, duplicate = false, message = "تم تسجيل الميزانية وخُصم المبلغ من الجرار." };
    }

    /// <summary>من عامل المزامنة: تعميم الوجهات وترحيل الميزانيات غير المرحّلة. لا يرمي عند غياب المركز.</summary>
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
            return "أدخل مبلغ الميزانية.";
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
                "SELECT TOP (200) BudgetID FROM dbo.CashBudgets WHERE RelayedAt IS NULL ORDER BY PaidAt;",
                local))
            await using (var reader = await read.ExecuteReaderAsync(cancellationToken))
            {
                while (await reader.ReadAsync(cancellationToken))
                {
                    pending.Add(reader.GetGuid(0));
                }
            }

            var centralReversals = await HasReversalColumnAsync(central, cancellationToken);
            foreach (var id in pending)
            {
                if (!await CopyBudgetAsync(local, central, id, centralReversals, cancellationToken))
                {
                    // قيد عكس والمركز لم يُحدَّث بعد: يبقى غير مُرحَّل حتى تحديث المركز.
                    continue;
                }

                await using var mark = new SqlCommand("UPDATE dbo.CashBudgets SET RelayedAt = SYSUTCDATETIME() WHERE BudgetID = @id;", local);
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
        "BudgetID, BusinessID, BranchID, POSStationID, DeviceID, CashSessionID, DestinationID, DestinationName, Amount, Note, UserID, UserName, PaidAt, Approved, ApprovedByUserID, ApprovedByName, ApprovedAt";

    /// <summary>ينسخ الميزانية للمركز (أو اعتمادها). false = قيد عكس والمركز بلا عمود العكس (لا يُعلَّم مُرحَّلاً).</summary>
    private static async Task<bool> CopyBudgetAsync(SqlConnection local, SqlConnection central, Guid id, bool centralReversals, CancellationToken cancellationToken)
    {
        var columns = await HasReversalColumnAsync(local, cancellationToken) ? CopyColumns + ", ReversalOfBudgetID" : CopyColumns;
        // الوصولات تُنسخ فقط إن كان العمود في الطرفين؛ مركز لم يُحدَّث يأخذ المجموع كما كان.
        if (await CashReceipts.HasColumnAsync(local, "CashBudgets", cancellationToken)
            && await CashReceipts.HasColumnAsync(central, "CashBudgets", cancellationToken))
        {
            columns += ", ReceiptsAmount";
        }

        var values = new Dictionary<string, object?>();
        await using (var read = new SqlCommand($"SELECT {columns} FROM dbo.CashBudgets WHERE BudgetID = @id;", local))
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

        if (values.TryGetValue("ReversalOfBudgetID", out var reversalOf) && !centralReversals)
        {
            if (reversalOf is not null)
            {
                return false;
            }

            values.Remove("ReversalOfBudgetID");
        }

        var names = values.Keys.ToArray();
        await using var write = new SqlCommand(
            $"""
            IF NOT EXISTS (SELECT 1 FROM dbo.CashBudgets WHERE BudgetID = @BudgetID)
                INSERT INTO dbo.CashBudgets ({string.Join(", ", names)}, RelayedAt)
                VALUES ({string.Join(", ", names.Select(name => "@" + name))}, SYSUTCDATETIME());
            ELSE IF @Approved = 1
                UPDATE dbo.CashBudgets
                SET Approved = 1, ApprovedByUserID = @ApprovedByUserID, ApprovedByName = @ApprovedByName, ApprovedAt = @ApprovedAt, RelayedAt = SYSUTCDATETIME()
                WHERE BudgetID = @BudgetID AND Approved = 0;
            """,
            central);
        foreach (var name in names)
        {
            if (name is "Amount" or "ReceiptsAmount")
            {
                AddMoney(write, "@" + name, (decimal)values[name]!);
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
            // نفس الميزانية عُكست على المركز وهنا قبل المزامنة: يبقى عكس المركز، ولا يتوقف الترحيل.
        }

        return true;
    }

    internal static async Task<bool> HasReversalColumnAsync(SqlConnection connection, CancellationToken cancellationToken)
    {
        await using var command = new SqlCommand("SELECT COL_LENGTH(N'dbo.CashBudgets', N'ReversalOfBudgetID');", connection);
        return await command.ExecuteScalarAsync(cancellationToken) is not null and not DBNull;
    }

    /// <summary>
    /// قيد العكس يُسجَّل على المركز حين تُعكس ميزانية فرع آخر من «التدقيق والمراجعة». الفرع صاحب الميزانية يسحبه هنا
    /// فيرتفع المتوقع في جراره (على الجلسة المفتوحة لنفس الجهاز، وإلا جلسة الميزانية الأصلية).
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
            var receiptsColumn = await CashReceipts.HasColumnAsync(central, "CashBudgets", cancellationToken)
                && await CashReceipts.HasColumnAsync(local, "CashBudgets", cancellationToken)
                ? ", ReceiptsAmount"
                : "";
            await using (var read = new SqlCommand(
                $"""
                SELECT TOP (500) {CopyColumns}, ReversalOfBudgetID{receiptsColumn}
                FROM dbo.CashBudgets
                WHERE ReversalOfBudgetID IS NOT NULL AND PaidAt >= DATEADD(DAY, -90, SYSUTCDATETIME())
                ORDER BY PaidAt DESC;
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
                        WHEN EXISTS (SELECT 1 FROM dbo.CashBudgets WHERE BudgetID = @id OR ReversalOfBudgetID = @original) THEN 0
                        WHEN EXISTS (SELECT 1 FROM dbo.CashBudgets WHERE BudgetID = @original) THEN 1
                        ELSE 0 END;
                    """,
                    local))
                {
                    check.Parameters.AddWithValue("@id", row["BudgetID"]!);
                    check.Parameters.AddWithValue("@original", row["ReversalOfBudgetID"]!);
                    if (Convert.ToInt32(await check.ExecuteScalarAsync(cancellationToken), CultureInfo.InvariantCulture) != 1)
                    {
                        continue;
                    }
                }

                row["CashSessionID"] = await CashExpenseService.TargetSessionAsync(
                    local, (Guid)row["BranchID"]!, (Guid)row["DeviceID"]!, row["CashSessionID"] as Guid?, cancellationToken);
                await InsertCopyAsync(local, row, relayed: true, cancellationToken);
            }
        }
        catch (SqlException)
        {
            // يُعاد في المزامنة التالية.
        }
    }

    /// <summary>يدرج صف ميزانية كما هو (أسماء الأعمدة مفاتيح القاموس). موجود مسبقاً = لا شيء.</summary>
    internal static async Task InsertCopyAsync(SqlConnection connection, IReadOnlyDictionary<string, object?> row, bool relayed, CancellationToken cancellationToken)
    {
        var names = row.Keys.ToArray();
        await using var insert = new SqlCommand(
            $"""
            INSERT INTO dbo.CashBudgets ({string.Join(", ", names)}, RelayedAt)
            VALUES ({string.Join(", ", names.Select(name => "@" + name))}, {(relayed ? "SYSUTCDATETIME()" : "NULL")});
            """,
            connection);
        foreach (var name in names)
        {
            if (name is "Amount" or "ReceiptsAmount")
            {
                AddMoney(insert, "@" + name, (decimal)row[name]!);
            }
            else if (name is "PaidAt" or "ApprovedAt")
            {
                insert.Parameters.Add("@" + name, System.Data.SqlDbType.DateTime2).Value = row[name] ?? DBNull.Value;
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
            IF EXISTS (SELECT 1 FROM dbo.CashBudgetDestinations WHERE DestinationID = @id)
                UPDATE dbo.CashBudgetDestinations
                SET Name = @name, IsDefault = @default, SortOrder = @sort, IsActive = @active, UpdatedAt = @at
                WHERE DestinationID = @id;
            ELSE IF NOT EXISTS (SELECT 1 FROM dbo.CashBudgetDestinations WHERE Name = @name)
                INSERT INTO dbo.CashBudgetDestinations (DestinationID, Name, IsDefault, SortOrder, IsActive, LegacySerial, CreatedAt, UpdatedAt)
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
            FROM dbo.CashBudgetDestinations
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

    private static async Task<IReadOnlyList<object>> ReadRecentBudgetsAsync(SqlConnection connection, Guid stationId, CancellationToken cancellationToken)
    {
        // آخر ميزانيات هذه النقطة (لا الوردية فقط) ليراها المدير ويدققها كما في «تدقيق الميزانيات» القديم.
        var rows = new List<object>();
        var receipts = await CashReceipts.SelectAsync(connection, "CashBudgets", cancellationToken);
        await using var command = new SqlCommand(
            $"""
            SELECT TOP (50) BudgetID, DestinationName, Amount, Note, UserName, PaidAt, Approved, ApprovedByName, {receipts}
            FROM dbo.CashBudgets
            WHERE POSStationID = @station
            ORDER BY PaidAt DESC;
            """,
            connection);
        command.Parameters.AddWithValue("@station", stationId);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            rows.Add(new
            {
                budgetId = reader.GetGuid(0),
                destination = reader.GetString(1),
                amount = reader.GetDecimal(2),
                note = reader.IsDBNull(3) ? null : reader.GetString(3),
                userName = reader.GetString(4),
                paidAt = DateTime.SpecifyKind(reader.GetDateTime(5), DateTimeKind.Utc).ToString("O", CultureInfo.InvariantCulture),
                approved = reader.GetBoolean(6),
                approvedBy = reader.IsDBNull(7) ? null : reader.GetString(7),
                receiptsAmount = reader.GetDecimal(8),
                cashAmount = CashReceipts.Cash(reader.GetDecimal(2), reader.GetDecimal(8)),
            });
        }

        return rows;
    }

    internal static async Task<bool> LocalReadyAsync(SqlConnection connection, CancellationToken cancellationToken)
    {
        await using var command = new SqlCommand(
            "SELECT CASE WHEN OBJECT_ID(N'dbo.CashBudgets', N'U') IS NOT NULL AND OBJECT_ID(N'dbo.CashBudgetDestinations', N'U') IS NOT NULL THEN 1 ELSE 0 END;",
            connection);
        return Convert.ToInt32(await command.ExecuteScalarAsync(cancellationToken), CultureInfo.InvariantCulture) == 1;
    }

    private static async Task RequireReadyAsync(SqlConnection local, CancellationToken cancellationToken)
    {
        if (!await LocalReadyAsync(local, cancellationToken))
        {
            throw new CashBudgetException("حدّث قاعدة البيانات أولاً (الميزانية غير مفعّلة بعد).", StatusCodes.Status409Conflict);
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
