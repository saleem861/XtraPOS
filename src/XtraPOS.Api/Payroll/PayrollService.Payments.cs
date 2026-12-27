using System.Data;
using Microsoft.Data.SqlClient;
using XtraPOS.Api.CentralHost;
using XtraPOS.Api.Sales;
using XtraPOS.Api.Security;
using static XtraPOS.Api.Attendance.AttendanceStore;

namespace XtraPOS.Api.Payroll;

/// <summary>
/// الدفع: من المستحق المعتمد، أو سلفة أو مكافأة تُصرف مباشرة. النقدي يخرج من جرار هذا الجهاز كصف في CashExpenses بالمعرّف نفسه:
/// تُحجز الدفعة أولاً، ثم يُخصم الجرار، ثم تُؤكَّد ويصدر سندها. انقطاع في الوسط يُكمله الطلب نفسه ولا يكرر شيئاً.
/// </summary>
public sealed partial class PayrollService
{
    /// <param name="Key">معرّف الدفعة.</param>
    /// <param name="Transferred">تحويل بنكي تم فعلاً. بدونه تبقى «بانتظار التأكيد» ولا تُعد مدفوعة ولا يصدر لها سند.</param>
    /// <param name="Installment">سلفة: قسط كل قسيمة. فارغ: كاملة من أول قسيمة.</param>
    public sealed record PayMoneyRequest(
        Guid Key, Guid EmployeeId, decimal? Amount, string? Method, string? Kind = null, string? Reference = null, string? Note = null, bool Transferred = false, decimal? Installment = null, DateOnly? RepayFrom = null);

    private sealed record PaymentRow(Guid Id, Guid Employee, string EmployeeName, string Kind, string Method, decimal Amount, string Status, int Number, Guid? AdvanceId, string? Note);

    private static readonly IReadOnlyDictionary<string, (Guid Destination, string Text)> CashKinds = new Dictionary<string, (Guid, string)>
    {
        ["Wage"] = (CashExpenseService.EmployeeWagesDestinationId, "دفعة مستحقات"),
        ["Advance"] = (CashExpenseService.SalaryAdvanceDestinationId, "سلفة"),
        ["Bonus"] = (CashExpenseService.BonusDestinationId, "مكافأة"),
        ["Overtime"] = (CashExpenseService.OvertimeDestinationId, "عمل إضافي"),
    };

    private static async Task<PaymentRow?> PaymentAsync(SqlConnection connection, SqlTransaction? transaction, Guid business, Guid id, CancellationToken cancellationToken) =>
        await OneAsync(Command(connection, transaction, "SELECT PaymentID, EmployeeID, EmployeeName, Kind, Method, Amount, Status, PaymentNumber, AdvanceID, Note FROM dbo.PayrollPayments WHERE PaymentID = @id AND BusinessID = @business;", ("@id", id), ("@business", business)),
            reader => new PaymentRow(reader.GetGuid(0), reader.GetGuid(1), reader.GetString(2), reader.GetString(3), reader.GetString(4), reader.GetDecimal(5), reader.GetString(6), reader.GetInt32(7), reader.IsDBNull(8) ? null : reader.GetGuid(8), Text(reader, 9)), cancellationToken);

    private static async Task<IReadOnlyList<object>> PaymentsAsync(SqlConnection connection, string where, int top, CancellationToken cancellationToken, params (string, object?)[] values) =>
        await ListAsync(Command(connection, null,
            $"""
             SELECT TOP ({top}) paid.PaymentID, paid.PaymentNumber, paid.EmployeeID, paid.EmployeeName, paid.Kind, paid.Method, paid.Amount, paid.Status, paid.CreatedAt, paid.CreatedByName, paid.BranchName, paid.Reference, paid.Note,
                    paid.ReversedAt, paid.ReversedByName, paid.ReverseReason, document.DocumentID, document.AckStatus, document.AckAt
             FROM dbo.PayrollPayments AS paid
             OUTER APPLY (SELECT TOP (1) DocumentID, AckStatus, AckAt FROM dbo.PayrollDocuments WHERE Kind = N'Receipt' AND SourceID = paid.PaymentID ORDER BY VersionNumber DESC) AS document
             WHERE paid.BusinessID = @business AND {where}
             ORDER BY paid.PaymentNumber DESC;
             """, values),
            reader => (object)new
            {
                id = reader.GetGuid(0), number = reader.GetInt32(1), employeeId = reader.GetGuid(2), employeeName = reader.GetString(3), kind = reader.GetString(4), method = reader.GetString(5), amount = reader.GetDecimal(6),
                status = reader.GetString(7), at = Utc(reader, 8), by = reader.GetString(9), branch = Text(reader, 10), reference = Text(reader, 11), note = Text(reader, 12),
                reversedAt = UtcOrNull(reader, 13), reversedBy = Text(reader, 14), reverseReason = Text(reader, 15), documentId = reader.IsDBNull(16) ? (Guid?)null : reader.GetGuid(16), ack = Text(reader, 17), ackAt = UtcOrNull(reader, 18),
            }, cancellationToken);

    public async Task<object> PayAsync(PosDeviceContext actor, PayMoneyRequest request, CancellationToken cancellationToken)
    {
        var kind = request.Kind ?? "Wage";
        if (request.Key == Guid.Empty || request.EmployeeId == Guid.Empty || !CashKinds.ContainsKey(kind)) throw new PayrollException("طلب الدفع غير مكتمل. أعد فتح الشاشة.");
        if (request.Method is not ("Cash" or "Bank")) throw new PayrollException("اختر طريقة الدفع.");
        if (CashExpenseService.CheckAmount(request.Amount) is string problem) throw new PayrollException(problem.Replace("النفقة", "الدفعة"));
        if (request.EmployeeId == actor.UserId && kind != "Wage") throw new PayrollException("لا أحد يصرف لنفسه سلفة أو مكافأة.", StatusCodes.Status403Forbidden);
        if (request.Installment is decimal installment && (installment <= 0 || decimal.Round(installment, 2) != installment)) throw new PayrollException("قيمة القسط غير صحيحة.");
        var amount = request.Amount!.Value;
        await using var connection = await OpenAsync(cancellationToken);
        await IngestAsync(connection, actor, cancellationToken);
        var settings = await SettingsAsync(connection, null, actor.BusinessId, cancellationToken);
        if (request.Method == "Bank" && !settings.Bank) throw new PayrollException("الدفع البنكي غير مفعّل في إعدادات الرواتب.", StatusCodes.Status409Conflict);
        if (kind == "Advance" && !settings.Advances) throw new PayrollException("السلف غير مفعّلة في إعدادات الرواتب.", StatusCodes.Status409Conflict);
        if (request.Method == "Cash") await RequireDrawerAsync(CashKinds[kind].Destination, cancellationToken);

        await using (var transaction = (SqlTransaction)await connection.BeginTransactionAsync(cancellationToken))
        {
            await LockEmployeeAsync(connection, transaction, request.EmployeeId, cancellationToken);
            var name = await RequireEmployeeAsync(connection, transaction, actor.BusinessId, request.EmployeeId, cancellationToken);
            if (await PaymentAsync(connection, transaction, actor.BusinessId, request.Key, cancellationToken) is { } saved)
            {
                if (saved.Employee != request.EmployeeId || saved.Amount != amount || saved.Method != request.Method || saved.Kind != kind) throw new PayrollException("رقم الطلب مستخدم لدفعة أخرى. أعد فتح الشاشة.", StatusCodes.Status409Conflict);
                if (saved.Status == "Reversed") throw new PayrollException("هذه الدفعة معكوسة.", StatusCodes.Status409Conflict);
            }
            else
            {
                IReadOnlyList<(Guid SlipId, decimal Amount)> parts = [];
                if (kind == "Wage")
                {
                    var slips = (await SlipsAsync(connection, transaction, actor.BusinessId, request.EmployeeId, cancellationToken)).Where(slip => slip.Status == "Approved").OrderBy(slip => slip.Number).ToList();
                    var remaining = slips.Sum(slip => slip.Net - slip.Paid);
                    parts = PayrollRules.Allocate(amount, slips.Select(slip => (slip.Id, slip.Net - slip.Paid)))
                        ?? throw new PayrollException(remaining <= 0 ? "لا مستحق معتمد متبقٍ لهذا الموظف. اعتمد مستحقه أولاً." : $"المتبقي المعتمد {PayrollRules.Money(remaining)}. لا يُدفع أكثر منه.", StatusCodes.Status409Conflict, new { remaining });
                    if (!settings.PartialPay && amount != remaining) throw new PayrollException($"الدفع الجزئي غير مفعّل. المتبقي {PayrollRules.Money(remaining)}.", StatusCodes.Status409Conflict);
                }

                var number = await NextNumberAsync(connection, transaction, actor.BusinessId, "PayrollPayments", "PaymentNumber", cancellationToken);
                await RunAsync(Command(connection, transaction,
                    """
                    INSERT INTO dbo.PayrollPayments (PaymentID, BusinessID, PaymentNumber, EmployeeID, EmployeeName, Kind, Method, Amount, Status, BranchID, BranchName, Reference, Note, CreatedByID, CreatedByName)
                    VALUES (@id, @business, @number, @employee, @name, @kind, @method, @amount, N'Pending', @branch, (SELECT BranchName FROM dbo.Branches WHERE BranchID = @branch), @reference, @note, @actor, @actorName);
                    """,
                    ("@id", request.Key), ("@business", actor.BusinessId), ("@number", number), ("@employee", request.EmployeeId), ("@name", name), ("@kind", kind), ("@method", request.Method), ("@amount", amount), ("@branch", actor.BranchId),
                    ("@reference", Cut(request.Reference, 100)), ("@note", Cut(request.Note, 300)), ("@actor", actor.UserId), ("@actorName", NameOf(actor))), cancellationToken);
                foreach (var (slip, part) in parts)
                {
                    await RunAsync(Command(connection, transaction, "INSERT INTO dbo.PayrollPaymentSlips (PaymentID, SlipID, Amount) VALUES (@id, @slip, @amount);", ("@id", request.Key), ("@slip", slip), ("@amount", part)), cancellationToken);
                }

                if (kind == "Advance") await InsertAdvanceAsync(connection, transaction, actor, request.Key, request.EmployeeId, name, amount, await TodayAsync(connection, transaction, cancellationToken), request.Installment, request.RepayFrom, false, request.Note, cancellationToken);
                await LogAsync(connection, transaction, actor, "PaymentCreated", request.EmployeeId, request.Key, new { number, kind, method = request.Method, amount }, cancellationToken);
            }

            await transaction.CommitAsync(cancellationToken);
        }

        var payment = (await PaymentAsync(connection, null, actor.BusinessId, request.Key, cancellationToken))!;
        if (payment.Status == "Pending")
        {
            if (payment.Method == "Cash") await TakeFromDrawerAsync(actor, payment, cancellationToken);
            if (payment.Method == "Cash" || request.Transferred) await ConfirmCoreAsync(connection, actor, payment, request.Reference, cancellationToken);
        }

        return await PaymentAnswerAsync(connection, actor.BusinessId, request.Key, null, cancellationToken);
    }

    private static async Task<object> PaymentAnswerAsync(SqlConnection connection, Guid business, Guid id, string? warning, CancellationToken cancellationToken) =>
        new { payment = (await PaymentsAsync(connection, "paid.PaymentID = @id", 1, cancellationToken, ("@business", business), ("@id", id))).Single(), warning };

    /// <summary>خرج المال فعلاً: تصير مدفوعة ويصدر سند استلامها بمبلغها هي.</summary>
    private static async Task ConfirmCoreAsync(SqlConnection connection, PosDeviceContext actor, PaymentRow payment, string? reference, CancellationToken cancellationToken)
    {
        await using var transaction = (SqlTransaction)await connection.BeginTransactionAsync(cancellationToken);
        await LockEmployeeAsync(connection, transaction, payment.Employee, cancellationToken);
        var changed = await RunAsync(Command(connection, transaction, "UPDATE dbo.PayrollPayments SET Status = N'Confirmed', ConfirmedAt = SYSUTCDATETIME(), Reference = ISNULL(@reference, Reference) WHERE PaymentID = @id AND Status = N'Pending';",
            ("@id", payment.Id), ("@reference", Cut(reference, 100))), cancellationToken);
        if (changed == 1)
        {
            await CreateReceiptAsync(connection, transaction, actor.BusinessId, payment.Id, cancellationToken);
            await LogAsync(connection, transaction, actor, "PaymentConfirmed", payment.Employee, payment.Id, new { number = payment.Number, amount = payment.Amount }, cancellationToken);
        }

        await transaction.CommitAsync(cancellationToken);
    }

    /// <summary>تأكيد تحويل بنكي، أو إكمال دفعة نقدية انقطعت قبل خصمها من الجرار.</summary>
    public async Task<object> ConfirmAsync(PosDeviceContext actor, Guid id, string? reference, CancellationToken cancellationToken)
    {
        await using var connection = await OpenAsync(cancellationToken);
        await IngestAsync(connection, actor, cancellationToken);
        var payment = await PaymentAsync(connection, null, actor.BusinessId, id, cancellationToken) ?? throw new PayrollException("الدفعة غير موجودة.", StatusCodes.Status404NotFound);
        if (payment.Status == "Reversed") throw new PayrollException("هذه الدفعة معكوسة.", StatusCodes.Status409Conflict);
        if (payment.Status == "Pending")
        {
            if (payment.Method == "Cash")
            {
                await RequireDrawerAsync(CashKinds[payment.Kind].Destination, cancellationToken);
                await TakeFromDrawerAsync(actor, payment, cancellationToken);
            }

            await ConfirmCoreAsync(connection, actor, payment, reference, cancellationToken);
        }

        return await PaymentAnswerAsync(connection, actor.BusinessId, id, null, cancellationToken);
    }

    /// <summary>عكس دفعة: يعود المبلغ متبقياً للموظف، والنقدي يعود للجرار الذي خرج منه. الدفعة وسندها يبقيان، والأجر المعتمد لا يتغير.</summary>
    public async Task<object> ReverseAsync(PosDeviceContext actor, Guid id, ReasonRequest request, CancellationToken cancellationToken)
    {
        var reason = Cut(request.Reason, 300) ?? throw new PayrollException("اكتب سبب العكس.");
        await using var connection = await OpenAsync(cancellationToken);
        await IngestAsync(connection, actor, cancellationToken);
        var payment = await PaymentAsync(connection, null, actor.BusinessId, id, cancellationToken) ?? throw new PayrollException("الدفعة غير موجودة.", StatusCodes.Status404NotFound);
        if (payment.Employee == actor.UserId) throw new PayrollException("لا أحد يعكس دفعة تخصه.", StatusCodes.Status403Forbidden);
        await using (var transaction = (SqlTransaction)await connection.BeginTransactionAsync(cancellationToken))
        {
            await LockEmployeeAsync(connection, transaction, payment.Employee, cancellationToken);
            payment = (await PaymentAsync(connection, transaction, actor.BusinessId, id, cancellationToken))!;
            if (payment.Status != "Reversed")
            {
                if (payment.Kind == "Advance")
                {
                    var advance = (await OpenAdvancesAsync(connection, transaction, actor.BusinessId, payment.Employee, cancellationToken)).FirstOrDefault(row => row.Item.Id == id);
                    if (payment.Status == "Confirmed" && advance?.Item.Remaining != payment.Amount) throw new PayrollException("سُدّد جزء من هذه السلفة، فلا تُعكس.", StatusCodes.Status409Conflict);
                    await RunAsync(Command(connection, transaction, "UPDATE dbo.PayrollAdvances SET Status = N'Cancelled' WHERE AdvanceID = @id;", ("@id", id)), cancellationToken);
                }

                await MarkReversedAsync(connection, transaction, id, NameOf(actor), reason, cancellationToken);
                await LogAsync(connection, transaction, actor, "PaymentReversed", payment.Employee, id, new { number = payment.Number, amount = payment.Amount, reason }, cancellationToken);
            }

            await transaction.CommitAsync(cancellationToken);
        }

        string? warning = null;
        if (payment is { Method: "Cash", Kind: not "Repay" })
        {
            try
            {
                await expenseReview.ReverseEmployeePaymentAsync(actor, id, $"عكس دفعة موظف رقم {payment.Number}: {reason}", cancellationToken);
            }
            catch (CashExpenseException exception) when (exception.StatusCode == StatusCodes.Status404NotFound || exception.Message.Contains("معكوسة مسبقاً", StringComparison.Ordinal))
            {
                // لم تخرج من الجرار أصلاً، أو عادت إليه مسبقاً.
            }
            catch (Exception exception) when (exception is CashExpenseException or SqlException or InvalidOperationException)
            {
                warning = $"عُكست الدفعة، لكن تعذر إرجاع المبلغ للجرار الآن: {exception.Message} اضغط «عكس» مرة أخرى لإكماله.";
            }
        }

        return await PaymentAnswerAsync(connection, actor.BusinessId, id, warning, cancellationToken);
    }

    /// <summary>السند الموقع يبقى موقعاً، ويظهر أن دفعته عُكست. وغير الموقع لا يعود قابلاً للتوقيع.</summary>
    private static Task MarkReversedAsync(SqlConnection connection, SqlTransaction transaction, Guid id, string by, string reason, CancellationToken cancellationToken) =>
        RunAsync(Command(connection, transaction,
            """
            UPDATE dbo.PayrollPayments SET Status = N'Reversed', ReversedAt = SYSUTCDATETIME(), ReversedByName = @by, ReverseReason = @reason WHERE PaymentID = @id AND Status <> N'Reversed';
            UPDATE dbo.PayrollDocuments SET AckStatus = N'Cancelled' WHERE Kind = N'Receipt' AND SourceID = @id AND AckStatus IN (N'Pending', N'Declined', N'Objection');
            """, ("@id", id), ("@by", by), ("@reason", reason)), cancellationToken);

    // ------------------------------------------------------------------ الجرار

    private async Task RequireDrawerAsync(Guid destination, CancellationToken cancellationToken)
    {
        try
        {
            await using var local = await expenses.OpenLocalAsync(cancellationToken);
            var ready = await ListAsync(Command(local, null,
                "SELECT CASE WHEN COL_LENGTH(N'dbo.CashExpenses', N'BeneficiaryID') IS NOT NULL AND EXISTS (SELECT 1 FROM dbo.CashExpenseDestinations WHERE DestinationID = @id) THEN 1 ELSE 0 END;", ("@id", destination)), reader => reader.GetInt32(0), cancellationToken);
            if (ready[0] != 1) throw new PayrollException("قاعدة هذا الجهاز لم تُحدَّث بعد لدفع الموظفين من الجرار. حدّث التطبيق ثم أعد المحاولة.", StatusCodes.Status409Conflict);
        }
        catch (Exception exception) when (exception is SqlException or InvalidOperationException)
        {
            throw new PayrollException("الدفع النقدي يخرج من جرار هذا الجهاز، وهو غير متاح الآن. لم يُحفظ شيء.", StatusCodes.Status503ServiceUnavailable);
        }
    }

    private async Task TakeFromDrawerAsync(PosDeviceContext actor, PaymentRow payment, CancellationToken cancellationToken)
    {
        try
        {
            var (destination, text) = CashKinds[payment.Kind];
            var session = await sessions.EnsureOpenAsync(actor, cancellationToken);
            await using var local = await expenses.OpenLocalAsync(cancellationToken);
            var direct = CentralFollowerRoute.Current is not null;
            await RunAsync(Command(local, null,
                """
                IF NOT EXISTS (SELECT 1 FROM dbo.CashExpenses WHERE ExpenseID = @id)
                    INSERT INTO dbo.CashExpenses
                        (ExpenseID, BusinessID, BranchID, POSStationID, DeviceID, CashSessionID, DestinationID, DestinationName, Amount, Note, UserID, UserName, SpentAt, RelayedAt, BeneficiaryID, BeneficiaryName)
                    SELECT @id, @business, @branch, @station, @device, @session, DestinationID, Name, @amount, @note, @user, @userName, SYSUTCDATETIME(), CASE WHEN @direct = 1 THEN SYSUTCDATETIME() END, @employee, @name
                    FROM dbo.CashExpenseDestinations WHERE DestinationID = @destination;
                """,
                ("@id", payment.Id), ("@business", actor.BusinessId), ("@branch", actor.BranchId), ("@station", actor.StationId), ("@device", actor.DeviceId), ("@session", session.CashSessionId), ("@destination", destination),
                // رقم السند وحده: اسم الموظف وما يخصه لا يظهران لمن يراجع الجرار.
                ("@amount", payment.Amount), ("@note", $"{text}، سند رقم {payment.Number}"), ("@user", actor.UserId), ("@userName", NameOf(actor)), ("@direct", direct), ("@employee", payment.Employee), ("@name", payment.EmployeeName)), cancellationToken);
            if (!direct) await expenses.SynchronizeAsync(cancellationToken);
        }
        catch (Exception exception) when (exception is SqlException or InvalidOperationException or CashSessionException or CashExpenseException)
        {
            logger.LogWarning(exception, "Payroll payment {Payment} was saved but not taken from the drawer.", payment.Id);
            throw new PayrollException("سُجّلت الدفعة ولم تُخصم من الجرار بعد. اضغط «دفع» مرة أخرى لإكمالها (لن تتكرر).", StatusCodes.Status503ServiceUnavailable, new { pending = true });
        }
    }

    /// <summary>
    /// ما سُجّل من شاشة «النفقات» لموظف (سلفة، مكافأة، عمل إضافي) يدخل حسابه، وعكس النفقة يعكسه، ودفعة خرجت من الجرار وانقطع تأكيدها تُؤكَّد.
    /// يعمل قبل كل قراءة أو تعديل، فلا يحتاج الجرار اتصالاً بالرواتب وقت الدفع.
    /// </summary>
    private async Task IngestAsync(SqlConnection connection, PosDeviceContext actor, CancellationToken cancellationToken)
    {
        (string, object?)[] scope =
        [
            ("@business", actor.BusinessId), ("@wage", CashExpenseService.EmployeeWagesDestinationId), ("@advance", CashExpenseService.SalaryAdvanceDestinationId),
            ("@bonus", CashExpenseService.BonusDestinationId), ("@overtime", CashExpenseService.OvertimeDestinationId),
        ];
        var rows = await ListAsync(Command(connection, null,
            """
            SELECT spent.ExpenseID, spent.BeneficiaryID, ISNULL(spent.BeneficiaryName, N'—'), spent.DestinationID, spent.Amount, spent.SpentAt, spent.BranchID, spent.Note, spent.UserID, spent.UserName, paid.Status, undo.UserName, undo.Note
            FROM dbo.CashExpenses AS spent
            LEFT JOIN dbo.PayrollPayments AS paid ON paid.PaymentID = spent.ExpenseID
            LEFT JOIN dbo.CashExpenses AS undo ON undo.ReversalOfExpenseID = spent.ExpenseID
            WHERE spent.BusinessID = @business AND spent.BeneficiaryID IS NOT NULL AND spent.ReversalOfExpenseID IS NULL AND spent.Amount > 0
              AND (paid.PaymentID IS NULL AND spent.DestinationID IN (@advance, @bonus, @overtime) OR paid.Status = N'Pending' OR (paid.Status = N'Confirmed' AND undo.ExpenseID IS NOT NULL));
            """, scope),
            reader => new
            {
                Id = reader.GetGuid(0), Employee = reader.GetGuid(1), Name = reader.GetString(2), Destination = reader.GetGuid(3), Amount = reader.GetDecimal(4), At = Utc(reader, 5), Branch = reader.GetGuid(6), Note = Text(reader, 7),
                User = reader.GetGuid(8), UserName = reader.GetString(9), Status = Text(reader, 10), UndoneBy = Text(reader, 11), UndoneWhy = Text(reader, 12),
            }, cancellationToken);
        foreach (var row in rows)
        {
            await using var transaction = (SqlTransaction)await connection.BeginTransactionAsync(cancellationToken);
            await LockEmployeeAsync(connection, transaction, row.Employee, cancellationToken);
            var recorder = actor with { UserId = row.User, DisplayName = row.UserName };
            var payment = await PaymentAsync(connection, transaction, actor.BusinessId, row.Id, cancellationToken);
            if (payment is null)
            {
                var kind = CashKinds.First(entry => entry.Value.Destination == row.Destination).Key;
                var number = await NextNumberAsync(connection, transaction, actor.BusinessId, "PayrollPayments", "PaymentNumber", cancellationToken);
                await RunAsync(Command(connection, transaction,
                    """
                    INSERT INTO dbo.PayrollPayments (PaymentID, BusinessID, PaymentNumber, EmployeeID, EmployeeName, Kind, Method, Amount, Status, BranchID, BranchName, Note, CreatedAt, CreatedByID, CreatedByName, ConfirmedAt)
                    VALUES (@id, @business, @number, @employee, @name, @kind, N'Cash', @amount, N'Confirmed', @branch, (SELECT BranchName FROM dbo.Branches WHERE BranchID = @branch), @note, @at, @actor, @actorName, @at);
                    """,
                    ("@id", row.Id), ("@business", actor.BusinessId), ("@number", number), ("@employee", row.Employee), ("@name", row.Name), ("@kind", kind), ("@amount", PayrollRules.Round(row.Amount)), ("@branch", row.Branch), ("@note", row.Note),
                    ("@at", row.At), ("@actor", row.User), ("@actorName", row.UserName)), cancellationToken);
                if (kind == "Advance") await InsertAdvanceAsync(connection, transaction, recorder, row.Id, row.Employee, row.Name, PayrollRules.Round(row.Amount), Attendance.AttendanceRules.LocalDay(row.At, Zone), null, null, false, row.Note, cancellationToken);
                await CreateReceiptAsync(connection, transaction, actor.BusinessId, row.Id, cancellationToken);
                await LogAsync(connection, transaction, recorder, "PaymentFromDrawer", row.Employee, row.Id, new { number, kind, amount = row.Amount }, cancellationToken);
            }
            else if (payment.Status == "Pending")
            {
                await RunAsync(Command(connection, transaction, "UPDATE dbo.PayrollPayments SET Status = N'Confirmed', ConfirmedAt = SYSUTCDATETIME() WHERE PaymentID = @id;", ("@id", row.Id)), cancellationToken);
                await CreateReceiptAsync(connection, transaction, actor.BusinessId, row.Id, cancellationToken);
                await LogAsync(connection, transaction, recorder, "PaymentConfirmed", row.Employee, row.Id, new { number = payment.Number, amount = payment.Amount }, cancellationToken);
            }

            if (row.UndoneBy is not null && payment?.Status != "Reversed")
            {
                if (payment?.Kind is null or "Advance")
                {
                    // عُكست السلفة من «النفقات» بعد أن سُدّد منها: ما خُصم من الموظف يعود له.
                    var left = (await OpenAdvancesAsync(connection, transaction, actor.BusinessId, row.Employee, cancellationToken)).FirstOrDefault(advance => advance.Item.Id == row.Id)?.Item.Remaining ?? 0;
                    var repaid = row.Destination == CashExpenseService.SalaryAdvanceDestinationId ? PayrollRules.Round(row.Amount) - left : 0;
                    if (repaid > 0) await InsertItemAsync(connection, transaction, actor, row.Employee, row.Name, "Refund", repaid, await TodayAsync(connection, transaction, cancellationToken), "سُدّد من سلفة عُكست", "Approved", "Rule", row.Id, cancellationToken);
                    await RunAsync(Command(connection, transaction, "UPDATE dbo.PayrollAdvances SET Status = N'Cancelled' WHERE AdvanceID = @id;", ("@id", row.Id)), cancellationToken);
                }

                await MarkReversedAsync(connection, transaction, row.Id, row.UndoneBy, row.UndoneWhy ?? "عُكست النفقة", cancellationToken);
                await LogAsync(connection, transaction, actor, "PaymentReversed", row.Employee, row.Id, new { by = row.UndoneBy, reason = row.UndoneWhy }, cancellationToken);
            }

            await transaction.CommitAsync(cancellationToken);
        }
    }
}
