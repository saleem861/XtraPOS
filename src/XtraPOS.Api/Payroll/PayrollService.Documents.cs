using System.Data;
using System.Security.Cryptography;
using System.Text.Encodings.Web;
using System.Text.Json;
using Microsoft.Data.SqlClient;
using XtraPOS.Api.Attendance;
using XtraPOS.Api.Customers;
using XtraPOS.Api.Security;
using static XtraPOS.Api.Attendance.AttendanceStore;

namespace XtraPOS.Api.Payroll;

/// <summary>
/// القسائم والسندات والتوقيع والأرشيف. التوقيع إقرار مستقل ببصمة الموظف على بصمة السند ومبلغه، لا مجرد دخوله،
/// ولا يوقعه غيره. والدفع مثبت سواء وقّع أم لا.
/// </summary>
public sealed partial class PayrollService
{
    private static readonly JsonSerializerOptions Canonical = new(JsonSerializerDefaults.Web) { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };
    private const int ChallengeMinutes = 3;
    private const int LinkMinutes = 15;
    private const string DocumentMissing = "المستند غير موجود.";

    private sealed record DocumentRow(Guid Id, string Kind, Guid SourceId, int Version, Guid Employee, string Content, byte[] Hash, DateTime CreatedAt, string Ack, DateTime? AckAt, string? AckNote, string? AckBy, string? SourceStatus);

    private static async Task<DocumentRow> DocumentAsync(SqlConnection connection, SqlTransaction? transaction, Guid business, Guid id, CancellationToken cancellationToken) =>
        await OneAsync(Command(connection, transaction,
            """
            SELECT document.DocumentID, document.Kind, document.SourceID, document.VersionNumber, document.EmployeeID, document.Content, document.ContentHash, document.CreatedAt, document.AckStatus, document.AckAt, document.AckNote, document.AckByName,
                   COALESCE(slip.Status, paid.Status)
            FROM dbo.PayrollDocuments AS document
            LEFT JOIN dbo.PayrollSlips AS slip ON document.Kind = N'Slip' AND slip.SlipID = document.SourceID
            LEFT JOIN dbo.PayrollPayments AS paid ON document.Kind = N'Receipt' AND paid.PaymentID = document.SourceID
            WHERE document.DocumentID = @id AND document.BusinessID = @business;
            """, ("@id", id), ("@business", business)),
            reader => new DocumentRow(reader.GetGuid(0), reader.GetString(1), reader.GetGuid(2), reader.GetInt32(3), reader.GetGuid(4), reader.GetString(5), (byte[])reader[6], Utc(reader, 7), reader.GetString(8), UtcOrNull(reader, 9), Text(reader, 10), Text(reader, 11), Text(reader, 12)),
            cancellationToken) ?? throw new PayrollException(DocumentMissing, StatusCodes.Status404NotFound);

    private static async Task<string> CompanyAsync(SqlConnection connection, SqlTransaction? transaction, Guid business, CancellationToken cancellationToken) =>
        await OneAsync(Command(connection, transaction, "SELECT BusinessName FROM dbo.Businesses WHERE BusinessID = @business;", ("@business", business)), reader => reader.GetString(0), cancellationToken) ?? "";

    private static Task SaveDocumentAsync(SqlConnection connection, SqlTransaction transaction, PayrollDocument document, string ack, CancellationToken cancellationToken)
    {
        var content = document.ToCanonical();
        return RunAsync(Command(connection, transaction,
            """
            IF NOT EXISTS (SELECT 1 FROM dbo.PayrollDocuments WHERE Kind = @kind AND SourceID = @source)
                INSERT INTO dbo.PayrollDocuments (DocumentID, BusinessID, Kind, SourceID, VersionNumber, EmployeeID, Content, ContentHash, AckStatus)
                VALUES (@id, @business, @kind, @source, @version, @employee, @content, @hash, @ack);
            """,
            ("@id", document.DocumentId), ("@business", document.CompanyId), ("@kind", document.Type), ("@source", document.SourceId), ("@version", document.Version), ("@employee", document.EmployeeId),
            ("@content", content), ("@hash", PayrollDocument.HashOf(content)), ("@ack", ack)), cancellationToken);
    }

    private static async Task CreateSlipDocumentAsync(
        SqlConnection connection, SqlTransaction transaction, PosDeviceContext actor, Guid slip, Person person, int number, PayrollDraft draft, List<PayrollLine> lines, CancellationToken cancellationToken) =>
        await SaveDocumentAsync(connection, transaction, new PayrollDocument
        {
            Type = "Slip",
            DocumentId = Guid.NewGuid(),
            CompanyId = actor.BusinessId,
            Company = await CompanyAsync(connection, transaction, actor.BusinessId, cancellationToken),
            SourceId = slip,
            Number = number,
            EmployeeId = person.Id,
            EmployeeName = person.Name,
            EmployeeNumber = person.Number,
            JobTitle = person.Job.JobTitle,
            IssuedOn = await TodayAsync(connection, transaction, cancellationToken),
            IssuedBy = NameOf(actor),
            PayType = person.Rate?.Type,
            Rate = person.Rate?.Amount,
            Cycle = person.CycleNow,
            From = draft.From,
            To = draft.To,
            Lines = lines.Select(line => new PayrollDocumentLine(line.Kind, line.Label, line.Quantity, line.Rate, line.Amount)).ToList(),
            Gross = draft.Gross,
            Deductions = draft.Deductions,
            Net = draft.Net,
            PreviousUnpaid = person.Unpaid,
            AdvancesLeft = person.AdvancesLeft + lines.Where(line => line.Kind == PayrollRules.AdvanceRepay).Sum(line => line.Amount),
        }, "None", cancellationToken);

    /// <summary>سند لدفعة مؤكدة. موجود مسبقاً = لا شيء.</summary>
    private static async Task CreateReceiptAsync(SqlConnection connection, SqlTransaction transaction, Guid business, Guid payment, CancellationToken cancellationToken)
    {
        var numbered = (await ListAsync(Command(connection, transaction, "SELECT CASE WHEN COL_LENGTH(N'dbo.Users', N'EmployeeNumber') IS NULL THEN 0 ELSE 1 END;"), reader => reader.GetInt32(0), cancellationToken))[0] == 1;
        var row = await OneAsync(Command(connection, transaction,
            $"""
             SELECT paid.PaymentNumber, paid.EmployeeID, paid.EmployeeName, paid.Kind, paid.Amount, paid.Method, paid.Reference, paid.ConfirmedAt, paid.CreatedByName, job.JobTitle, {(numbered ? "staff.EmployeeNumber" : "CAST(NULL AS nvarchar(50))")}
             FROM dbo.PayrollPayments AS paid LEFT JOIN dbo.StaffEmployment AS job ON job.EmployeeID = paid.EmployeeID LEFT JOIN dbo.Users AS staff ON staff.UserID = paid.EmployeeID
             WHERE paid.PaymentID = @id AND paid.Status = N'Confirmed';
             """, ("@id", payment)),
            reader => new
            {
                Number = reader.GetInt32(0), Employee = reader.GetGuid(1), Name = reader.GetString(2), Kind = reader.GetString(3), Amount = reader.GetDecimal(4), Method = reader.GetString(5), Reference = Text(reader, 6),
                PaidOn = AttendanceRules.LocalDay(Utc(reader, 7), Zone), By = reader.GetString(8), Title = Text(reader, 9), EmployeeNumber = Text(reader, 10),
            }, cancellationToken);
        if (row is null) return;
        var covers = await ListAsync(Command(connection, transaction,
            """
            SELECT slip.SlipNumber, slip.FromDate, slip.ToDate, part.Amount,
                   slip.Net - (SELECT SUM(other.Amount) FROM dbo.PayrollPaymentSlips AS other INNER JOIN dbo.PayrollPayments AS paid ON paid.PaymentID = other.PaymentID AND paid.Status = N'Confirmed' WHERE other.SlipID = slip.SlipID)
            FROM dbo.PayrollPaymentSlips AS part INNER JOIN dbo.PayrollSlips AS slip ON slip.SlipID = part.SlipID
            WHERE part.PaymentID = @id ORDER BY slip.SlipNumber;
            """, ("@id", payment)), reader => new PayrollDocumentPart(reader.GetInt32(0), Day(reader, 1), Day(reader, 2), reader.GetDecimal(3), reader.GetDecimal(4)), cancellationToken);
        await SaveDocumentAsync(connection, transaction, new PayrollDocument
        {
            Type = "Receipt",
            DocumentId = Guid.NewGuid(),
            CompanyId = business,
            Company = await CompanyAsync(connection, transaction, business, cancellationToken),
            SourceId = payment,
            Number = row.Number,
            EmployeeId = row.Employee,
            EmployeeName = row.Name,
            EmployeeNumber = row.EmployeeNumber,
            JobTitle = row.Title,
            IssuedOn = row.PaidOn,
            IssuedBy = row.By,
            Kind = row.Kind,
            Amount = row.Amount,
            Method = row.Method,
            Reference = row.Reference,
            Covers = covers,
            AckText = PayrollDocument.AckTextOf(row.Kind, row.Amount, row.PaidOn, covers),
        }, "Pending", cancellationToken);
    }

    // ------------------------------------------------------------------ العرض والأرشيف

    /// <param name="self">من «مستحقاتي»: مستندات الموظف نفسه وحدها، وغيرها كأنه غير موجود.</param>
    public async Task<object> ReadDocumentAsync(PosDeviceContext actor, Guid id, bool self, CancellationToken cancellationToken)
    {
        await using var connection = await OpenAsync(cancellationToken);
        var row = await DocumentAsync(connection, null, actor.BusinessId, id, cancellationToken);
        if (self && row.Employee != actor.UserId) throw new PayrollException(DocumentMissing, StatusCodes.Status404NotFound);
        return await DocumentViewAsync(connection, actor, row, cancellationToken);
    }

    private static async Task<object> DocumentViewAsync(SqlConnection connection, PosDeviceContext actor, DocumentRow row, CancellationToken cancellationToken)
    {
        var signature = await OneAsync(Command(connection, null, "SELECT SignatureID, SignedAt FROM dbo.PayrollSignatures WHERE DocumentID = @id AND VersionNumber = @version;", ("@id", row.Id), ("@version", row.Version)),
            reader => new { id = reader.GetGuid(0), at = Utc(reader, 1) }, cancellationToken);
        var payments = row.Kind != "Slip" ? [] : await PaymentsAsync(connection, "paid.PaymentID IN (SELECT PaymentID FROM dbo.PayrollPaymentSlips WHERE SlipID = @slip)", 50, cancellationToken, ("@business", actor.BusinessId), ("@slip", row.SourceId));
        return new
        {
            id = row.Id,
            content = PayrollDocument.Read(row.Content),
            hash = Convert.ToHexString(row.Hash).ToLowerInvariant(),
            intact = CryptographicOperations.FixedTimeEquals(PayrollDocument.HashOf(row.Content), row.Hash),
            createdAt = row.CreatedAt,
            timeZone = Zone.Id,
            status = row.SourceStatus,
            ack = row.Ack,
            ackAt = row.AckAt,
            ackNote = row.AckNote,
            ackBy = row.AckBy,
            signature,
            payments,
            mine = row.Employee == actor.UserId,
        };
    }

    public sealed record ArchiveFilter(DateOnly? From, DateOnly? To, Guid? EmployeeId, string? Kind, string? Ack, int? Number);

    public async Task<object> ArchiveAsync(PosDeviceContext actor, ArchiveFilter filter, CancellationToken cancellationToken)
    {
        await using var connection = await OpenAsync(cancellationToken);
        await IngestAsync(connection, actor, cancellationToken);
        var today = await TodayAsync(connection, null, cancellationToken);
        var (start, end) = Sales.SalesInquiryLocal.LocalDayBounds(filter.From ?? today.AddDays(-90), filter.To ?? today, Zone);
        var rows = await ListAsync(Command(connection, null,
            """
            SELECT TOP (500) document.DocumentID, document.Kind, document.EmployeeID, COALESCE(slip.EmployeeName, paid.EmployeeName), COALESCE(slip.SlipNumber, paid.PaymentNumber), COALESCE(slip.Net, paid.Amount), COALESCE(slip.Status, paid.Status),
                   document.AckStatus, document.AckAt, document.CreatedAt, COALESCE(slip.ApprovedByName, paid.CreatedByName), paid.Kind, paid.Method, slip.FromDate, slip.ToDate, paid.BranchName,
                   (SELECT SUM(part.Amount) FROM dbo.PayrollPaymentSlips AS part INNER JOIN dbo.PayrollPayments AS money ON money.PaymentID = part.PaymentID AND money.Status = N'Confirmed' WHERE part.SlipID = slip.SlipID)
            FROM dbo.PayrollDocuments AS document
            LEFT JOIN dbo.PayrollSlips AS slip ON document.Kind = N'Slip' AND slip.SlipID = document.SourceID
            LEFT JOIN dbo.PayrollPayments AS paid ON document.Kind = N'Receipt' AND paid.PaymentID = document.SourceID
            WHERE document.BusinessID = @business AND document.CreatedAt >= @start AND document.CreatedAt < @end
              AND (@employee IS NULL OR document.EmployeeID = @employee) AND (@kind IS NULL OR document.Kind = @kind) AND (@ack IS NULL OR document.AckStatus = @ack)
              AND (@number IS NULL OR COALESCE(slip.SlipNumber, paid.PaymentNumber) = @number)
            ORDER BY document.CreatedAt DESC;
            """, ("@business", actor.BusinessId), ("@start", start), ("@end", end), ("@kind", filter.Kind), ("@ack", filter.Ack))
            .With("@employee", SqlDbType.UniqueIdentifier, filter.EmployeeId).With("@number", SqlDbType.Int, filter.Number),
            reader => new
            {
                id = reader.GetGuid(0), kind = reader.GetString(1), employeeId = reader.GetGuid(2), employeeName = reader.GetString(3), number = reader.GetInt32(4), amount = reader.GetDecimal(5), status = reader.GetString(6),
                ack = reader.GetString(7), ackAt = UtcOrNull(reader, 8), at = Utc(reader, 9), by = reader.GetString(10), paymentKind = Text(reader, 11), method = Text(reader, 12), from = DayOrNull(reader, 13), to = DayOrNull(reader, 14),
                branch = Text(reader, 15), paid = reader.IsDBNull(16) ? 0m : reader.GetDecimal(16),
            }, cancellationToken);
        return new { today, timeZone = Zone.Id, rows };
    }

    /// <summary>إعادة التحقق من الأصل: بصمة المحتوى المحفوظ، ثم توقيع الهاتف نفسه بالمفتاح العام وقت التوقيع.</summary>
    public async Task<object> VerifyAsync(PosDeviceContext actor, Guid id, CancellationToken cancellationToken)
    {
        await using var connection = await OpenAsync(cancellationToken);
        var row = await DocumentAsync(connection, null, actor.BusinessId, id, cancellationToken);
        var hash = PayrollDocument.HashOf(row.Content);
        var intact = CryptographicOperations.FixedTimeEquals(hash, row.Hash);
        var evidence = await OneAsync(Command(connection, null,
            """
            SELECT SignatureID, VersionNumber, ContentHash, PaymentID, Amount, EmployeeID, EmployeeName, AckText, Challenge, CredentialID, AuthenticatorData, ClientDataJSON, Signature, PublicKeyX, PublicKeyY, RpID, Origin, SignedAt
            FROM dbo.PayrollSignatures WHERE DocumentID = @id;
            """, ("@id", id)),
            reader => new
            {
                Id = reader.GetGuid(0), Version = reader.GetInt32(1), Hash = (byte[])reader[2], Payment = reader.GetGuid(3), Amount = reader.GetDecimal(4), Employee = reader.GetGuid(5), Name = reader.GetString(6), Text = reader.GetString(7),
                Challenge = reader.GetString(8), Credential = (byte[])reader[9], Auth = (byte[])reader[10], Client = reader.GetString(11), Signature = (byte[])reader[12], X = (byte[])reader[13], Y = (byte[])reader[14],
                RpId = reader.GetString(15), Origin = reader.GetString(16), At = Utc(reader, 17),
            }, cancellationToken);
        string? failure = null;
        if (evidence is not null)
        {
            var document = PayrollDocument.Read(row.Content);
            if (!CryptographicOperations.FixedTimeEquals(evidence.Hash, hash) || evidence.Version != row.Version || evidence.Payment != row.SourceId || evidence.Employee != row.Employee || evidence.Amount != document.Amount || evidence.Text != document.AckText)
            {
                failure = "التوقيع لا يخص هذا المحتوى.";
            }
            else
            {
                try
                {
                    PasskeyCeremony.VerifyAssertion(evidence.Client, evidence.Auth, evidence.Signature, evidence.X, evidence.Y, evidence.Challenge, evidence.RpId, new HashSet<string>(StringComparer.Ordinal) { evidence.Origin });
                }
                catch (Exception exception) when (exception is PasskeyRejectedException or FormatException or CryptographicException)
                {
                    failure = exception.Message;
                }
            }
        }

        await LogAsync(connection, null, actor, "DocumentVerified", row.Employee, id, new { intact, signed = evidence is not null, failure }, cancellationToken);
        return new
        {
            intact,
            hash = Convert.ToHexString(hash).ToLowerInvariant(),
            signed = evidence is not null,
            valid = evidence is not null && failure is null,
            failure,
            evidence = evidence is null ? null : new
            {
                signatureId = evidence.Id, employeeName = evidence.Name, amount = evidence.Amount, text = evidence.Text, at = evidence.At, method = "WebAuthn (ES256)", rpId = evidence.RpId, origin = evidence.Origin,
                credentialId = PasskeyCeremony.Encode(evidence.Credential), challenge = evidence.Challenge, clientData = evidence.Client, authenticatorData = PasskeyCeremony.Encode(evidence.Auth),
                signature = PasskeyCeremony.Encode(evidence.Signature), publicKeyX = PasskeyCeremony.Encode(evidence.X), publicKeyY = PasskeyCeremony.Encode(evidence.Y), content = row.Content,
            },
        };
    }

    // ------------------------------------------------------------------ التوقيع

    public sealed record SigningKey(byte[] Credential, byte[] X, byte[] Y);

    public sealed record SignRequest(string? Challenge, string? CredentialId, string? ClientDataJSON, string? AuthenticatorData, string? Signature);

    private static async Task<DocumentRow> SignableAsync(SqlConnection connection, SqlTransaction? transaction, PosDeviceContext actor, Guid id, CancellationToken cancellationToken)
    {
        var row = await DocumentAsync(connection, transaction, actor.BusinessId, id, cancellationToken);
        if (row.Employee != actor.UserId) throw new PayrollException(DocumentMissing, StatusCodes.Status404NotFound);
        if (row.Kind != "Receipt") throw new PayrollException("القسيمة للاطلاع. التوقيع على سند الدفعة بعد استلامها.", StatusCodes.Status409Conflict);
        if (row.Ack == "Signed") throw new PayrollException("هذا السند موقّع مسبقاً.", StatusCodes.Status409Conflict, new { signed = true });
        if (row.SourceStatus != "Confirmed" || row.Ack is "Cancelled" or "Paper") throw new PayrollException("هذا السند لم يعد بانتظار التوقيع.", StatusCodes.Status409Conflict);
        return row;
    }

    /// <summary>تحدٍّ لمرة واحدة ودقائق معدودة، مربوط بالموظف وجهازه وهذا السند بإصداره وبصمته ومبلغه.</summary>
    public async Task<object> ChallengeAsync(PosDeviceContext actor, Guid id, IReadOnlyList<SigningKey>? keys, string rpId, CancellationToken cancellationToken)
    {
        await using var connection = await OpenAsync(cancellationToken);
        if (!(await SettingsAsync(connection, null, actor.BusinessId, cancellationToken)).Passkey) return new { available = false, enabled = false };
        var row = await SignableAsync(connection, null, actor, id, cancellationToken);
        if (keys is null) return new { available = false, enabled = false };
        if (keys.Count == 0) return new { available = true, enabled = false };
        var challenge = PasskeyCeremony.Encode(PasskeyCeremony.CreateChallenge());
        await RunAsync(Command(connection, null,
            """
            DELETE FROM dbo.PayrollChallenges WHERE ExpiresAt < DATEADD(DAY, -1, SYSUTCDATETIME());
            INSERT INTO dbo.PayrollChallenges (Challenge, BusinessID, EmployeeID, DeviceID, DocumentID, VersionNumber, ContentHash, PaymentID, Amount, ExpiresAt)
            VALUES (@challenge, @business, @employee, @device, @document, @version, @hash, @payment, @amount, DATEADD(MINUTE, @minutes, SYSUTCDATETIME()));
            """,
            ("@challenge", challenge), ("@business", actor.BusinessId), ("@employee", actor.UserId), ("@device", actor.DeviceId), ("@document", id), ("@version", row.Version), ("@hash", row.Hash), ("@payment", row.SourceId),
            ("@amount", PayrollDocument.Read(row.Content).Amount!.Value), ("@minutes", ChallengeMinutes)), cancellationToken);
        return new { available = true, enabled = true, challenge, rpId, credentials = keys.Select(key => PasskeyCeremony.Encode(key.Credential)) };
    }

    /// <summary>
    /// استهلاك التحدي وتسجيل التوقيع وتغيير حالة السند معاملة واحدة. توقيع مرفوض يستهلك تحديه ولا يغيّر السند.
    /// </summary>
    public async Task<object> SignAsync(PosDeviceContext actor, Guid id, SignRequest request, IReadOnlyList<SigningKey>? keys, string rpId, IReadOnlySet<string> origins, CancellationToken cancellationToken)
    {
        await using var connection = await OpenAsync(cancellationToken);
        await using var transaction = (SqlTransaction)await connection.BeginTransactionAsync(cancellationToken);
        await LockEmployeeAsync(connection, transaction, actor.UserId, cancellationToken);
        var row = await SignableAsync(connection, transaction, actor, id, cancellationToken);
        var document = PayrollDocument.Read(row.Content);
        var bound = await OneAsync(Command(connection, transaction,
            """
            UPDATE dbo.PayrollChallenges SET UsedAt = SYSUTCDATETIME()
            OUTPUT inserted.VersionNumber, inserted.ContentHash, inserted.PaymentID, inserted.Amount
            WHERE Challenge = @challenge AND UsedAt IS NULL AND ExpiresAt > SYSUTCDATETIME() AND BusinessID = @business AND EmployeeID = @employee AND DeviceID = @device AND DocumentID = @document;
            """, ("@challenge", request.Challenge ?? ""), ("@business", actor.BusinessId), ("@employee", actor.UserId), ("@device", actor.DeviceId), ("@document", id)),
            reader => new { Version = reader.GetInt32(0), Hash = (byte[])reader[1], Payment = reader.GetGuid(2), Amount = reader.GetDecimal(3) }, cancellationToken)
            ?? throw new PayrollException("انتهت مهلة التوقيع أو استُعمل طلبه. أعد المحاولة.", StatusCodes.Status409Conflict);
        string? refused = null;
        byte[] credential = [], auth = [], signature = [];
        var client = "";
        SigningKey? key = null;
        if (bound.Version != row.Version || bound.Payment != row.SourceId || bound.Amount != document.Amount || !bound.Hash.SequenceEqual(row.Hash) || !PayrollDocument.HashOf(row.Content).SequenceEqual(row.Hash))
        {
            refused = "تغيّر السند منذ عرضه. افتحه من جديد.";
        }
        else
        {
            try
            {
                credential = PasskeyCeremony.Decode(request.CredentialId ?? "");
                auth = PasskeyCeremony.Decode(request.AuthenticatorData ?? "");
                signature = PasskeyCeremony.Decode(request.Signature ?? "");
                client = System.Text.Encoding.UTF8.GetString(PasskeyCeremony.Decode(request.ClientDataJSON ?? ""));
                key = keys?.FirstOrDefault(own => own.Credential.SequenceEqual(credential)) ?? throw new PasskeyRejectedException("UNKNOWN_KEY", "هذه ليست بصمتك المفعّلة على هذا الهاتف.");
                PasskeyCeremony.VerifyAssertion(client, auth, signature, key.X, key.Y, request.Challenge!, rpId, origins);
            }
            catch (Exception exception) when (exception is PasskeyRejectedException or FormatException or CryptographicException)
            {
                refused = exception is PasskeyRejectedException ? exception.Message : "بيانات البصمة غير صالحة.";
            }
        }

        if (refused is not null)
        {
            await LogAsync(connection, transaction, actor, "SignRefused", actor.UserId, id, new { refused }, cancellationToken);
            await transaction.CommitAsync(cancellationToken);
            throw new PayrollException($"{refused} لم يُسجَّل توقيع.", StatusCodes.Status403Forbidden);
        }

        using var parsed = JsonDocument.Parse(client);
        await RunAsync(Command(connection, transaction,
            """
            INSERT INTO dbo.PayrollSignatures
                (SignatureID, BusinessID, DocumentID, VersionNumber, ContentHash, PaymentID, Amount, EmployeeID, EmployeeName, DeviceID, AckText, Challenge, CredentialID, AuthenticatorData, ClientDataJSON, Signature, PublicKeyX, PublicKeyY, RpID, Origin)
            VALUES (@id, @business, @document, @version, @hash, @payment, @amount, @employee, @name, @device, @text, @challenge, @credential, @auth, @client, @signature, @x, @y, @rp, @origin);
            UPDATE dbo.PayrollDocuments SET AckStatus = N'Signed', AckAt = SYSUTCDATETIME(), AckByName = @name, AckNote = NULL WHERE DocumentID = @document;
            """,
            ("@id", Guid.NewGuid()), ("@business", actor.BusinessId), ("@document", id), ("@version", row.Version), ("@hash", row.Hash), ("@payment", row.SourceId), ("@amount", bound.Amount), ("@employee", actor.UserId), ("@name", document.EmployeeName),
            ("@device", actor.DeviceId), ("@text", document.AckText), ("@challenge", request.Challenge), ("@credential", credential), ("@auth", auth), ("@client", client), ("@signature", signature), ("@x", key!.X), ("@y", key.Y), ("@rp", rpId),
            ("@origin", parsed.RootElement.GetProperty("origin").GetString())), cancellationToken);
        await LogAsync(connection, transaction, actor, "ReceiptSigned", actor.UserId, id, new { number = document.Number, amount = bound.Amount }, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return await DocumentViewAsync(connection, actor, await DocumentAsync(connection, null, actor.BusinessId, id, cancellationToken), cancellationToken);
    }

    /// <summary>رمز مؤقت يفتح السند على هاتف الموظف. لا اسم فيه ولا مبلغ، ولا يفتح شيئاً لغير صاحبه.</summary>
    public async Task<object> LinkAsync(PosDeviceContext actor, Guid id, string? page, CancellationToken cancellationToken)
    {
        if (page is null) throw new PayrollException("التوقيع ببصمة الهاتف يحتاج موقع الشركة على الإنترنت، وهو غير معد على هذا الجهاز. وثّق الاستلام بورقة موقعة.", StatusCodes.Status409Conflict);
        await using var connection = await OpenAsync(cancellationToken);
        var row = await DocumentAsync(connection, null, actor.BusinessId, id, cancellationToken);
        if (row.Kind != "Receipt" || row.SourceStatus != "Confirmed" || row.Ack is not ("Pending" or "Declined" or "Objection")) throw new PayrollException("هذا السند ليس بانتظار التوقيع.", StatusCodes.Status409Conflict);
        var token = PasskeyCeremony.Encode(RandomNumberGenerator.GetBytes(32));
        await RunAsync(Command(connection, null,
            """
            -- رمز جديد يبطل ما قبله للسند نفسه.
            DELETE FROM dbo.PayrollSignLinks WHERE DocumentID = @document OR ExpiresAt < SYSUTCDATETIME();
            INSERT INTO dbo.PayrollSignLinks (TokenHash, BusinessID, DocumentID, VersionNumber, ExpiresAt, CreatedByName) VALUES (@hash, @business, @document, @version, DATEADD(MINUTE, @minutes, SYSUTCDATETIME()), @by);
            """, ("@hash", PasskeyCeremony.Hash(System.Text.Encoding.UTF8.GetBytes(token))), ("@business", actor.BusinessId), ("@document", id), ("@version", row.Version), ("@minutes", LinkMinutes), ("@by", NameOf(actor))), cancellationToken);
        await LogAsync(connection, null, actor, "SignLinkCreated", row.Employee, id, null, cancellationToken);
        return new { url = page + token, minutes = LinkMinutes };
    }

    public async Task<object> OpenLinkAsync(PosDeviceContext actor, string token, CancellationToken cancellationToken)
    {
        await using var connection = await OpenAsync(cancellationToken);
        var found = await ListAsync(Command(connection, null,
            """
            SELECT link.DocumentID FROM dbo.PayrollSignLinks AS link INNER JOIN dbo.PayrollDocuments AS document ON document.DocumentID = link.DocumentID AND document.VersionNumber = link.VersionNumber
            WHERE link.TokenHash = @hash AND link.BusinessID = @business AND link.ExpiresAt > SYSUTCDATETIME() AND document.EmployeeID = @employee;
            """, ("@hash", PasskeyCeremony.Hash(System.Text.Encoding.UTF8.GetBytes(token))), ("@business", actor.BusinessId), ("@employee", actor.UserId)), reader => reader.GetGuid(0), cancellationToken);
        if (found.Count == 0) throw new PayrollException("انتهى هذا الرمز، أو أنه ليس لحسابك. اطلب رمزاً جديداً.", StatusCodes.Status404NotFound);
        return new { documentId = found[0] };
    }

    public sealed record RespondRequest(string? Action, string? Note);

    /// <summary>رفض التوقيع أو اعتراض من الموظف. لا يغيّر الدفعة ولا المستحق، ويصل المسؤول للرد.</summary>
    public async Task<object> RespondAsync(PosDeviceContext actor, Guid? id, RespondRequest request, CancellationToken cancellationToken)
    {
        var declined = request.Action == "decline";
        var note = Cut(request.Note, 500) ?? throw new PayrollException(declined ? "اكتب سبب عدم التوقيع." : "اكتب اعتراضك.");
        await using var connection = await OpenAsync(cancellationToken);
        await using var transaction = (SqlTransaction)await connection.BeginTransactionAsync(cancellationToken);
        await LockEmployeeAsync(connection, transaction, actor.UserId, cancellationToken);
        if (id is Guid document)
        {
            var row = await DocumentAsync(connection, transaction, actor.BusinessId, document, cancellationToken);
            if (row.Employee != actor.UserId) throw new PayrollException(DocumentMissing, StatusCodes.Status404NotFound);
            // سند موقّع يبقى موقّعاً، والاعتراض عليه يُسجَّل مستقلاً.
            await RunAsync(Command(connection, transaction, "UPDATE dbo.PayrollDocuments SET AckStatus = @ack, AckAt = SYSUTCDATETIME(), AckNote = @note, AckByName = @by WHERE DocumentID = @id AND AckStatus IN (N'Pending', N'Declined', N'Objection');",
                ("@id", document), ("@ack", declined ? "Declined" : "Objection"), ("@note", Cut(note, 300)), ("@by", NameOf(actor))), cancellationToken);
        }

        var objection = Guid.NewGuid();
        await RunAsync(Command(connection, transaction, "INSERT INTO dbo.PayrollObjections (ObjectionID, BusinessID, EmployeeID, EmployeeName, DocumentID, Note) VALUES (@id, @business, @employee, @name, @document, @note);",
            ("@id", objection), ("@business", actor.BusinessId), ("@employee", actor.UserId), ("@name", NameOf(actor)), ("@note", declined ? Cut($"لم يوقّع: {note}", 500) : note))
            .With("@document", SqlDbType.UniqueIdentifier, id), cancellationToken);
        await LogAsync(connection, transaction, actor, declined ? "SignDeclined" : "Objection", actor.UserId, id ?? objection, new { note }, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return new { message = "وصل اعتراضك للمسؤول." };
    }

    public async Task<object> ReplyAsync(PosDeviceContext actor, Guid id, ReasonRequest request, CancellationToken cancellationToken)
    {
        var reply = Cut(request.Reason, 500) ?? throw new PayrollException("اكتب الرد.");
        await using var connection = await OpenAsync(cancellationToken);
        var employee = await ListAsync(Command(connection, null,
            "UPDATE dbo.PayrollObjections SET Reply = @reply, RepliedAt = SYSUTCDATETIME(), RepliedByName = @by OUTPUT inserted.EmployeeID WHERE ObjectionID = @id AND BusinessID = @business AND RepliedAt IS NULL AND EmployeeID <> @actor;",
            ("@id", id), ("@business", actor.BusinessId), ("@reply", reply), ("@by", NameOf(actor)), ("@actor", actor.UserId)), reader => reader.GetGuid(0), cancellationToken);
        if (employee.Count == 0) throw new PayrollException("الاعتراض غير موجود أو رُدّ عليه.", StatusCodes.Status404NotFound);
        await LogAsync(connection, null, actor, "ObjectionAnswered", employee[0], id, new { reply }, cancellationToken);
        return new { message = "أُرسل الرد للموظف." };
    }

    /// <summary>استلام موثق بورقة موقعة لمن لا يستطيع التوقيع بالبصمة. تبقى حالته «إثبات ورقي» ولا تصير «موقّع إلكترونياً».</summary>
    public async Task<object> PaperAsync(PosDeviceContext actor, Guid id, ReasonRequest request, CancellationToken cancellationToken)
    {
        var note = Cut(request.Reason, 300) ?? throw new PayrollException("اكتب أين حُفظت الورقة الموقعة ولماذا لم يوقّع ببصمته.");
        await using var connection = await OpenAsync(cancellationToken);
        var row = await DocumentAsync(connection, null, actor.BusinessId, id, cancellationToken);
        if (row.Employee == actor.UserId) throw new PayrollException("لا أحد يثبت استلام نفسه.", StatusCodes.Status403Forbidden);
        var changed = await RunAsync(Command(connection, null,
            "UPDATE dbo.PayrollDocuments SET AckStatus = N'Paper', AckAt = SYSUTCDATETIME(), AckNote = @note, AckByName = @by WHERE DocumentID = @id AND Kind = N'Receipt' AND AckStatus IN (N'Pending', N'Declined', N'Objection');",
            ("@id", id), ("@note", note), ("@by", NameOf(actor))), cancellationToken);
        if (changed == 0) throw new PayrollException("هذا السند ليس بانتظار التوقيع.", StatusCodes.Status409Conflict);
        await LogAsync(connection, null, actor, "PaperReceipt", row.Employee, id, new { note }, cancellationToken);
        return await DocumentViewAsync(connection, actor, await DocumentAsync(connection, null, actor.BusinessId, id, cancellationToken), cancellationToken);
    }

    /// <summary>بطاقة «مستحقاتي» في الرئيسية: خفيفة، وتختفي بصمت لمن لا مستحقات له أو قبل تحديث القاعدة.</summary>
    public async Task<object> MineSummaryAsync(PosDeviceContext actor, CancellationToken cancellationToken)
    {
        var none = new { shown = false, pending = 0, unpaid = 0m };
        try
        {
            await using var connection = await OpenAsync(cancellationToken);
            if (!(await SettingsAsync(connection, null, actor.BusinessId, cancellationToken)).EmployeeAccount) return none;
            var row = (await ListAsync(Command(connection, null,
                """
                SELECT (SELECT COUNT(*) FROM dbo.PayrollDocuments WHERE BusinessID = @business AND EmployeeID = @employee AND AckStatus = N'Pending'),
                       ISNULL((SELECT SUM(Net) FROM dbo.PayrollSlips WHERE BusinessID = @business AND EmployeeID = @employee AND Status = N'Approved'), 0)
                       - ISNULL((SELECT SUM(Amount) FROM dbo.PayrollPayments WHERE BusinessID = @business AND EmployeeID = @employee AND Kind = N'Wage' AND Status = N'Confirmed'), 0),
                       CASE WHEN EXISTS (SELECT 1 FROM dbo.PayrollDocuments WHERE BusinessID = @business AND EmployeeID = @employee)
                              OR ISNULL((SELECT TOP (1) PayType FROM dbo.StaffPay WHERE BusinessID = @business AND EmployeeID = @employee ORDER BY EffectiveFrom DESC, PayID DESC), N'None') <> N'None' THEN 1 ELSE 0 END;
                """, ("@business", actor.BusinessId), ("@employee", actor.UserId)), reader => (Pending: reader.GetInt32(0), Unpaid: reader.GetDecimal(1), Shown: reader.GetInt32(2) == 1), cancellationToken))[0];
            return new { shown = row.Shown, pending = row.Pending, unpaid = row.Unpaid };
        }
        catch (AttendanceException)
        {
            return none;
        }
    }
}
