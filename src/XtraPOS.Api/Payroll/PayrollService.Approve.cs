using Microsoft.Data.SqlClient;
using XtraPOS.Api.Sales;
using XtraPOS.Api.Security;
using static XtraPOS.Api.Attendance.AttendanceStore;

namespace XtraPOS.Api.Payroll;

/// <summary>اعتماد القسيمة وإلغاؤها. بعد الاعتماد لا يتغير فيها شيء: أي فرق لاحق سطر تصحيح في قسيمة تالية.</summary>
public sealed partial class PayrollService
{
    /// <param name="Key">معرّف القسيمة الجديدة: إعادة الإرسال بعد انقطاع لا تعتمد مرتين.</param>
    /// <param name="Net">الصافي الذي رآه المسؤول. إن تغيّر منذ عرضه لا يُعتمد شيء.</param>
    /// <param name="Chosen">ما يُخصم من كل بند أو سلفة، إن غيّره عن المقترح.</param>
    public sealed record ApproveRequest(Guid Key, Guid EmployeeId, DateOnly? Through, decimal Net, Dictionary<Guid, decimal>? Chosen);

    private sealed record SlipRow(
        Guid Id, int Number, string Cycle, DateOnly From, DateOnly To, decimal Gross, decimal Deductions, decimal Net, string Status, DateTime ApprovedAt, string ApprovedBy, string? CancelReason, decimal Paid, Guid? DocumentId);

    private static Task<List<SlipRow>> SlipsAsync(SqlConnection connection, SqlTransaction? transaction, Guid business, Guid employee, CancellationToken cancellationToken) =>
        ListAsync(Command(connection, transaction,
            """
            SELECT slip.SlipID, slip.SlipNumber, slip.Cycle, slip.FromDate, slip.ToDate, slip.Gross, slip.Deductions, slip.Net, slip.Status, slip.ApprovedAt, slip.ApprovedByName, slip.CancelReason,
                   ISNULL((SELECT SUM(part.Amount) FROM dbo.PayrollPaymentSlips AS part INNER JOIN dbo.PayrollPayments AS paid ON paid.PaymentID = part.PaymentID AND paid.Status <> N'Reversed' WHERE part.SlipID = slip.SlipID), 0),
                   (SELECT TOP (1) DocumentID FROM dbo.PayrollDocuments AS document WHERE document.Kind = N'Slip' AND document.SourceID = slip.SlipID ORDER BY document.VersionNumber DESC)
            FROM dbo.PayrollSlips AS slip WHERE slip.BusinessID = @business AND slip.EmployeeID = @employee
            ORDER BY slip.SlipNumber DESC;
            """, ("@business", business), ("@employee", employee)),
            reader => new SlipRow(reader.GetGuid(0), reader.GetInt32(1), reader.GetString(2), Day(reader, 3), Day(reader, 4), reader.GetDecimal(5), reader.GetDecimal(6), reader.GetDecimal(7), reader.GetString(8),
                Utc(reader, 9), reader.GetString(10), Text(reader, 11), reader.GetDecimal(12), reader.IsDBNull(13) ? null : reader.GetGuid(13)), cancellationToken);

    public async Task<object> ApproveAsync(PosDeviceContext actor, ApproveRequest request, CancellationToken cancellationToken)
    {
        if (request.Key == Guid.Empty || request.EmployeeId == Guid.Empty) throw new PayrollException("طلب الاعتماد غير مكتمل. أعد فتح الشاشة.");
        if (request.EmployeeId == actor.UserId) throw new PayrollException(SelfForbidden, StatusCodes.Status403Forbidden);
        await using var connection = await OpenAsync(cancellationToken);
        await IngestAsync(connection, actor, cancellationToken);
        await using var transaction = (SqlTransaction)await connection.BeginTransactionAsync(cancellationToken);
        await LockEmployeeAsync(connection, transaction, request.EmployeeId, cancellationToken);
        var name = await RequireEmployeeAsync(connection, transaction, actor.BusinessId, request.EmployeeId, cancellationToken);
        var known = await ListAsync(Command(connection, transaction, "SELECT EmployeeID, SlipNumber FROM dbo.PayrollSlips WHERE SlipID = @id;", ("@id", request.Key)), reader => (Employee: reader.GetGuid(0), Number: reader.GetInt32(1)), cancellationToken);
        if (known.Count > 0)
        {
            return known[0].Employee == request.EmployeeId
                ? new { slipId = request.Key, number = known[0].Number, replay = true }
                : throw new PayrollException("رقم الطلب مستخدم لقسيمة أخرى. أعد فتح الشاشة.", StatusCodes.Status409Conflict);
        }

        var settings = await SettingsAsync(connection, transaction, actor.BusinessId, cancellationToken);
        var (today, through) = await ThroughAsync(connection, transaction, request.Through, cancellationToken);
        if (settings.StartDate is not DateOnly start || start > through)
        {
            throw new PayrollException(settings.StartDate is DateOnly later ? $"الرواتب تبدأ من {PayrollRules.Text(later)}. لا يُعتمد شيء قبلها." : "حدد تاريخ بدء الرواتب من «الإعدادات» أولاً.", StatusCodes.Status409Conflict);
        }

        var person = (await LoadAsync(connection, transaction, actor.BusinessId, request.EmployeeId, through, settings, request.Chosen, cancellationToken)).Single();
        var draft = person.Draft;
        // سطر سلفة أو خصم بصفر معروض في المسودة ليعدّله المسؤول، ولا مكان له في القسيمة.
        var lines = draft.Lines.Where(line => line.Amount != 0).ToList();
        if (draft.Gross < 0) throw new PayrollException(draft.Problems[^1], StatusCodes.Status409Conflict);
        if (lines.Count == 0) throw new PayrollException("لا مستحق جديد لهذا الموظف حتى هذا اليوم.", StatusCodes.Status409Conflict);
        if (draft.Net != request.Net)
        {
            throw new PayrollException($"تغيّر المستحق منذ عرضه: صار {PayrollRules.Money(draft.Net)}. راجعه ثم اعتمد.", StatusCodes.Status409Conflict, new { net = draft.Net });
        }

        var number = await NextNumberAsync(connection, transaction, actor.BusinessId, "PayrollSlips", "SlipNumber", cancellationToken);
        var cycle = person.CycleNow;
        await RunAsync(Command(connection, transaction,
            """
            INSERT INTO dbo.PayrollSlips (SlipID, BusinessID, SlipNumber, EmployeeID, EmployeeName, Cycle, FromDate, ToDate, Gross, Deductions, Net, ApprovedByID, ApprovedByName)
            VALUES (@id, @business, @number, @employee, @name, @cycle, @from, @to, @gross, @deductions, @net, @actor, @actorName);
            """,
            ("@id", request.Key), ("@business", actor.BusinessId), ("@number", number), ("@employee", person.Id), ("@name", name), ("@cycle", cycle), ("@from", draft.From), ("@to", draft.To),
            ("@gross", draft.Gross), ("@deductions", draft.Deductions), ("@net", draft.Net), ("@actor", actor.UserId), ("@actorName", NameOf(actor))), cancellationToken);
        for (var index = 0; index < lines.Count; index++)
        {
            var line = lines[index];
            await RunAsync(Command(connection, transaction, "INSERT INTO dbo.PayrollSlipLines (SlipID, LineIndex, Kind, Label, Quantity, Rate, Amount, SourceID) VALUES (@id, @index, @kind, @label, @quantity, @rate, @amount, @source);",
                ("@id", request.Key), ("@index", index), ("@kind", line.Kind), ("@label", line.Label), ("@quantity", line.Quantity), ("@rate", line.Rate), ("@amount", line.Amount), ("@source", line.SourceId)), cancellationToken);
        }

        foreach (var day in draft.Days)
        {
            await RunAsync(Command(connection, transaction, "INSERT INTO dbo.PayrollDays (SlipID, EmployeeID, WorkDate, Kind, BranchID, Minutes, Amount) VALUES (@id, @employee, @date, @kind, @branch, @minutes, @amount);",
                ("@id", request.Key), ("@employee", person.Id), ("@date", day.Date), ("@kind", day.Kind), ("@branch", day.BranchId ?? NoBranch), ("@minutes", day.Minutes), ("@amount", day.Amount)), cancellationToken);
        }

        await SettleErrorsAsync(connection, transaction, actor, person.Id, number, lines, cancellationToken);
        await CreateSlipDocumentAsync(connection, transaction, actor, request.Key, person, number, draft, lines, cancellationToken);
        await LogAsync(connection, transaction, actor, "SlipApproved", person.Id, request.Key, new { number, from = draft.From, to = draft.To, net = draft.Net, problems = person.Problems }, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return new { slipId = request.Key, number, replay = false };
    }

    /// <summary>خطأ الجرار يُغلق «مسوّى من الراتب» هنا فقط: حين تستوفيه قسيمة معتمدة كاملاً.</summary>
    private static async Task SettleErrorsAsync(SqlConnection connection, SqlTransaction transaction, PosDeviceContext actor, Guid employee, int number, List<PayrollLine> lines, CancellationToken cancellationToken)
    {
        foreach (var line in lines.Where(line => line.Kind == PayrollRules.Shortage && -line.Amount == line.Open))
        {
            var error = await ListAsync(Command(connection, transaction, "SELECT SourceID, Amount FROM dbo.PayrollItems WHERE ItemID = @id AND Source = N'CashError' AND SourceID IS NOT NULL;", ("@id", line.SourceId)),
                reader => (Id: reader.GetGuid(0), Amount: reader.GetDecimal(1)), cancellationToken);
            if (error.Count > 0) await EmployeeCashErrorService.SettleFromPayrollAsync(connection, transaction, actor, employee, error[0].Id, error[0].Amount, $"خُصم في قسيمة رقم {number}", cancellationToken);
        }
    }

    public sealed record ReasonRequest(string? Reason);

    /// <summary>إلغاء قسيمة لم يُدفع منها شيء: تعود أيامها وبنودها للمسودة، وتبقى هي في الأرشيف ملغاة بسببها.</summary>
    public async Task<object> CancelSlipAsync(PosDeviceContext actor, Guid slipId, ReasonRequest request, CancellationToken cancellationToken)
    {
        var reason = Cut(request.Reason, 300) ?? throw new PayrollException("اكتب سبب الإلغاء.");
        await using var connection = await OpenAsync(cancellationToken);
        var employee = (await ListAsync(Command(connection, null, "SELECT EmployeeID FROM dbo.PayrollSlips WHERE SlipID = @id AND BusinessID = @business;", ("@id", slipId), ("@business", actor.BusinessId)), reader => reader.GetGuid(0), cancellationToken))
            .Cast<Guid?>().FirstOrDefault() ?? throw new PayrollException("القسيمة غير موجودة.", StatusCodes.Status404NotFound);
        if (employee == actor.UserId) throw new PayrollException(SelfForbidden, StatusCodes.Status403Forbidden);
        await using var transaction = (SqlTransaction)await connection.BeginTransactionAsync(cancellationToken);
        await LockEmployeeAsync(connection, transaction, employee, cancellationToken);
        var slips = await SlipsAsync(connection, transaction, actor.BusinessId, employee, cancellationToken);
        var slip = slips.Single(row => row.Id == slipId);
        if (slip.Status != "Approved") throw new PayrollException("القسيمة ملغاة مسبقاً.", StatusCodes.Status409Conflict);
        if (slip.Paid > 0) throw new PayrollException("دُفع من هذه القسيمة. اعكس الدفعة أولاً، أو اترك الفرق يظهر تصحيحاً في القسيمة التالية.", StatusCodes.Status409Conflict);
        var settled = await ListAsync(Command(connection, transaction, "SELECT COUNT(*) FROM dbo.PayrollSlipLines WHERE SlipID = @id AND Kind = N'Shortage';", ("@id", slipId)), reader => reader.GetInt32(0), cancellationToken);
        if (settled[0] > 0) throw new PayrollException("في القسيمة نقص جرار سُوّي على خطئه. صحّح بمبلغ «إرجاع مبلغ» بدل إلغائها.", StatusCodes.Status409Conflict);
        // تصحيح في قسيمة لاحقة بُني على هذه: تُلغى الأحدث أولاً.
        var later = await ListAsync(Command(connection, transaction,
            """
            SELECT COUNT(*) FROM dbo.PayrollDays AS mine INNER JOIN dbo.PayrollDays AS other ON other.EmployeeID = mine.EmployeeID AND other.WorkDate = mine.WorkDate AND other.Kind = mine.Kind AND other.SlipID <> mine.SlipID
            INNER JOIN dbo.PayrollSlips AS slip ON slip.SlipID = other.SlipID AND slip.Status = N'Approved'
            WHERE mine.SlipID = @id AND mine.Kind <> N'Extra' AND slip.SlipNumber > @number;
            """, ("@id", slipId), ("@number", slip.Number)), reader => reader.GetInt32(0), cancellationToken);
        if (later[0] > 0) throw new PayrollException("قسيمة أحدث تصحح أيام هذه القسيمة. ألغِ الأحدث أولاً.", StatusCodes.Status409Conflict);
        await RunAsync(Command(connection, transaction, "UPDATE dbo.PayrollSlips SET Status = N'Cancelled', CancelledAt = SYSUTCDATETIME(), CancelledByName = @by, CancelReason = @reason WHERE SlipID = @id;",
            ("@id", slipId), ("@by", NameOf(actor)), ("@reason", reason)), cancellationToken);
        await LogAsync(connection, transaction, actor, "SlipCancelled", employee, slipId, new { number = slip.Number, net = slip.Net, reason }, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return new { message = $"أُلغيت القسيمة رقم {slip.Number}." };
    }
}
