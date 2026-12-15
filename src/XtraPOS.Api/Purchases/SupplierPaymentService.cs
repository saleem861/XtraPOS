using System.Data;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Data.SqlClient;
using XtraPOS.Api.Inventory;
using XtraPOS.Api.Security;

namespace XtraPOS.Api.Purchases;

/// <summary>
/// «دفع التجار»، المرحلة 2: دفعات بشيك لتاجر مع توزيعها على فواتيره، وإلغاؤها بقيد عكسي.
/// تُكتب على المركز وحده في معاملة واحدة (لا صندوق صادر): رقم الشيك فريد لكل الفروع، ودفتر التاجر مصدر واحد.
/// المركز غير متاح = لا يُحفظ شيء. تكرار الطلب نفسه (ClientRequestId) يرجع الدفعة المحفوظة ولا يكررها.
/// دفعات المركز تتسلسل لكل تاجر بقفل تطبيقي، فلا تتجاوز دفعتان متزامنتان متبقي الفاتورة.
/// </summary>
public sealed class SupplierPaymentService(InventoryCountService counting, PurchaseService purchases)
{
    private const string CentralRequired = "المركز غير متاح الآن. دفعات التجار تُسجَّل على المركز فقط، ولم يُحفظ شيء.";
    private const string CentralNotUpdated = "المركز لم يُحدَّث بعد لدفعات التجار (الترحيل 051). شغّل النسخة المحدثة على المركز.";
    private const string SaveFailed = "تعذر الحفظ على المركز. لم يُحفظ شيء.";
    private const string PaymentNotFound = "الدفعة غير موجودة.";
    private const string ChequeIndex = "UX_SupplierPayments_Cheque";

    // ------------------------------------------------------------------
    // العقود
    // ------------------------------------------------------------------

    public sealed class PayRequest
    {
        public Guid? ClientRequestId { get; set; }
        public string? SupplierName { get; set; }
        public Guid? BankId { get; set; }
        public string? ChequeNumber { get; set; }
        public DateOnly? PaymentDate { get; set; }
        public DateOnly? DueDate { get; set; }
        public decimal? Amount { get; set; }
        public string? ReceiverName { get; set; }
        public bool AllowOnAccount { get; set; }
        public List<AllocationRequest>? Allocations { get; set; }
    }

    public sealed class AllocationRequest
    {
        public Guid? InvoiceId { get; set; }
        public decimal? Amount { get; set; }
    }

    public sealed class ReverseRequest
    {
        public string? Reason { get; set; }
        public DateOnly? Date { get; set; }
    }

    public sealed class BankRequest
    {
        public string? Name { get; set; }
    }

    private sealed record PaymentRow(Guid PaymentId, string SupplierName, string SupplierKey, decimal Amount, string Status, string? ChequeNumber);

    // ------------------------------------------------------------------
    // الاستعلام
    // ------------------------------------------------------------------

    /// <summary>
    /// كشف التاجر لشاشة الدفع: رصيده، وفواتيره المثبّتة بمتبقي كل فاتورة وحالتها (الأقدم أولاً)،
    /// ودفعاته مع توزيعها، وما دُفع «على الحساب»، والبنوك مع الرقم المقترح للشيك التالي.
    /// </summary>
    public async Task<object> StatementAsync(PosDeviceContext actor, string? supplier, CancellationToken cancellationToken)
    {
        var key = PurchaseRules.SupplierKey(supplier);
        if (key.Length == 0) throw new PurchaseException("اختر التاجر.");
        await purchases.TryPublishAsync(cancellationToken);
        await using var central = await OpenCentralAsync(cancellationToken);

        string? name = null;
        decimal balance = 0;
        await using (var command = new SqlCommand(
            """
            SELECT TOP (1) SupplierName FROM dbo.SupplierLedger
            WHERE BusinessID = @business AND SupplierKey = @key
            ORDER BY CreatedAt DESC;
            """,
            central))
        {
            Id(command, "@business", actor.BusinessId);
            Text(command, "@key", key, 200);
            name = await command.ExecuteScalarAsync(cancellationToken) as string;
        }

        await using (var command = new SqlCommand(
            "SELECT COALESCE(SUM(Amount), 0) FROM dbo.SupplierLedger WHERE BusinessID = @business AND SupplierKey = @key;",
            central))
        {
            Id(command, "@business", actor.BusinessId);
            Text(command, "@key", key, 200);
            balance = Convert.ToDecimal(await command.ExecuteScalarAsync(cancellationToken));
        }

        var allocated = new Dictionary<Guid, decimal>();
        var allocationRows = new List<(Guid PaymentId, Guid InvoiceId, decimal Amount, int? InvoiceNumber, string Status)>();
        await using (var command = new SqlCommand(
            """
            SELECT alloc.PaymentID, alloc.InvoiceID, alloc.Amount, pay.Status,
                   (SELECT TOP (1) ledger.InvoiceNumber FROM dbo.SupplierLedger AS ledger
                    WHERE ledger.InvoiceID = alloc.InvoiceID AND ledger.InvoiceNumber IS NOT NULL
                    ORDER BY ledger.CreatedAt DESC)
            FROM dbo.SupplierPaymentAllocations AS alloc
            INNER JOIN dbo.SupplierPayments AS pay ON pay.PaymentID = alloc.PaymentID
            WHERE pay.BusinessID = @business AND pay.SupplierKey = @key;
            """,
            central))
        {
            Id(command, "@business", actor.BusinessId);
            Text(command, "@key", key, 200);
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                var status = reader.GetString(3);
                var amount = reader.GetDecimal(2);
                var invoiceId = reader.GetGuid(1);
                allocationRows.Add((reader.GetGuid(0), invoiceId, amount, reader.IsDBNull(4) ? (int?)null : reader.GetInt32(4), status));
                if (status == SupplierPaymentStatuses.Active) allocated[invoiceId] = allocated.GetValueOrDefault(invoiceId) + amount;
            }
        }

        var invoices = new List<object>();
        await using (var command = new SqlCommand(
            """
            SELECT ledger.InvoiceID, MAX(ledger.InvoiceNumber), MAX(ledger.SupplierInvoiceNumber),
                   MAX(CASE WHEN ledger.EntryType = N'Invoice' THEN ledger.EntryDate END), SUM(ledger.Amount)
            FROM dbo.SupplierLedger AS ledger
            WHERE ledger.BusinessID = @business AND ledger.SupplierKey = @key AND ledger.InvoiceID IS NOT NULL
            GROUP BY ledger.InvoiceID
            HAVING SUM(ledger.Amount) > 0
            ORDER BY MAX(CASE WHEN ledger.EntryType = N'Invoice' THEN ledger.EntryDate END), MAX(ledger.InvoiceNumber);
            """,
            central))
        {
            Id(command, "@business", actor.BusinessId);
            Text(command, "@key", key, 200);
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                var invoiceId = reader.GetGuid(0);
                var total = reader.GetDecimal(4);
                var paid = allocated.GetValueOrDefault(invoiceId);
                invoices.Add(new
                {
                    invoiceId,
                    invoiceNumber = reader.IsDBNull(1) ? (int?)null : reader.GetInt32(1),
                    supplierInvoiceNumber = NullableString(reader, 2),
                    invoiceDate = reader.IsDBNull(3) ? (DateOnly?)null : DateOnly.FromDateTime(reader.GetDateTime(3)),
                    total,
                    allocated = paid,
                    remaining = SupplierPaymentRules.Remaining(total, paid),
                    status = SupplierPaymentRules.Settlement(total, paid),
                });
            }
        }

        var payments = new List<(Guid PaymentId, object Row)>();
        decimal activeTotal = 0;
        await using (var command = new SqlCommand(
            """
            SELECT TOP (200) pay.PaymentID, pay.Amount, pay.PaymentDate, pay.DueDate, pay.ChequeNumber, bank.BankName, pay.ReceiverName,
                   pay.Status, pay.CreatedByName, pay.CreatedAt, pay.ReversedByName, pay.ReversedAt, pay.ReverseReason, pay.Method
            FROM dbo.SupplierPayments AS pay
            LEFT JOIN dbo.Banks AS bank ON bank.BankID = pay.BankID
            WHERE pay.BusinessID = @business AND pay.SupplierKey = @key
            ORDER BY pay.CreatedAt DESC, pay.PaymentID;
            """,
            central))
        {
            Id(command, "@business", actor.BusinessId);
            Text(command, "@key", key, 200);
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                var paymentId = reader.GetGuid(0);
                var status = reader.GetString(7);
                var lines = allocationRows
                    .Where(row => row.PaymentId == paymentId)
                    .Select(row => (object)new { invoiceId = row.InvoiceId, invoiceNumber = row.InvoiceNumber, amount = row.Amount })
                    .ToList();
                payments.Add((paymentId, new
                {
                    paymentId,
                    amount = reader.GetDecimal(1),
                    paymentDate = DateOnly.FromDateTime(reader.GetDateTime(2)),
                    dueDate = reader.IsDBNull(3) ? (DateOnly?)null : DateOnly.FromDateTime(reader.GetDateTime(3)),
                    chequeNumber = NullableString(reader, 4),
                    bankName = NullableString(reader, 5),
                    receiverName = NullableString(reader, 6),
                    status,
                    createdByName = NullableString(reader, 8),
                    createdAt = Utc(reader.GetDateTime(9)),
                    reversedByName = NullableString(reader, 10),
                    reversedAt = reader.IsDBNull(11) ? (DateTime?)null : Utc(reader.GetDateTime(11)),
                    reverseReason = NullableString(reader, 12),
                    method = reader.GetString(13),
                    allocations = lines,
                }));
            }
        }

        await using (var command = new SqlCommand(
            "SELECT COALESCE(SUM(Amount), 0) FROM dbo.SupplierPayments WHERE BusinessID = @business AND SupplierKey = @key AND Status = N'Active';",
            central))
        {
            Id(command, "@business", actor.BusinessId);
            Text(command, "@key", key, 200);
            activeTotal = Convert.ToDecimal(await command.ExecuteScalarAsync(cancellationToken));
        }

        var activeAllocated = allocationRows.Where(row => row.Status == SupplierPaymentStatuses.Active).Sum(row => row.Amount);
        return new
        {
            supplierName = name ?? PurchaseRules.CleanName(supplier),
            balance,
            onAccount = PurchaseRules.Round4(Math.Max(0m, activeTotal - activeAllocated)),
            invoices,
            payments = payments.Select(payment => payment.Row).ToList(),
            banks = await BanksAsync(central, actor.BusinessId, cancellationToken),
        };
    }

    public async Task<object> BanksAsync(PosDeviceContext actor, CancellationToken cancellationToken)
    {
        await using var central = await OpenCentralAsync(cancellationToken);
        return new { banks = await BanksAsync(central, actor.BusinessId, cancellationToken) };
    }

    /// <summary>
    /// إضافة بنك من زر «+». الاسم الموجود (بعد توحيد الهمزات والمسافات) يُرجَع كما هو ولا يتكرر.
    /// </summary>
    public async Task<object> AddBankAsync(PosDeviceContext actor, BankRequest request, CancellationToken cancellationToken)
    {
        var name = SupplierPaymentRules.CleanBankName(request.Name);
        var bankKey = PurchaseRules.SupplierKey(name);
        if (bankKey.Length > SupplierPaymentRules.MaxBankNameLength) bankKey = bankKey[..SupplierPaymentRules.MaxBankNameLength];
        if (bankKey.Length == 0) throw new PurchaseException("اكتب اسم البنك.");

        await using var central = await OpenCentralAsync(cancellationToken);
        Guid bankId;
        try
        {
            bankId = await InsertOrFindBankAsync(central, actor, name, bankKey, cancellationToken);
        }
        catch (SqlException exception) when (exception.Number is 2601 or 2627)
        {
            // أضافه جهاز آخر في اللحظة نفسها: يُقرأ الموجود.
            bankId = await InsertOrFindBankAsync(central, actor, name, bankKey, cancellationToken);
        }
        catch (SqlException)
        {
            throw new PurchaseException(SaveFailed, StatusCodes.Status503ServiceUnavailable);
        }

        return new { bankId, banks = await BanksAsync(central, actor.BusinessId, cancellationToken) };
    }

    private static async Task<Guid> InsertOrFindBankAsync(SqlConnection central, PosDeviceContext actor, string name, string bankKey, CancellationToken cancellationToken)
    {
        await using var command = new SqlCommand(
            """
            DECLARE @existing uniqueidentifier = (SELECT BankID FROM dbo.Banks WHERE BusinessID = @business AND BankKey = @key);
            IF @existing IS NULL
            BEGIN
                SET @existing = @id;
                INSERT INTO dbo.Banks (BankID, BusinessID, BankName, BankKey, IsActive, CreatedByName)
                VALUES (@id, @business, @name, @key, 1, @by);
            END
            ELSE
                UPDATE dbo.Banks SET IsActive = 1 WHERE BankID = @existing AND IsActive = 0;
            SELECT @existing;
            """,
            central);
        Id(command, "@id", Guid.NewGuid());
        Id(command, "@business", actor.BusinessId);
        Text(command, "@name", name, 100);
        Text(command, "@key", bankKey, 100);
        Text(command, "@by", actor.DisplayName, 200);
        return (Guid)(await command.ExecuteScalarAsync(cancellationToken))!;
    }

    private static async Task<List<object>> BanksAsync(SqlConnection central, Guid businessId, CancellationToken cancellationToken)
    {
        var banks = new List<object>();
        await using var command = new SqlCommand(
            """
            SELECT bank.BankID, bank.BankName,
                   (SELECT TOP (1) pay.ChequeNumber FROM dbo.SupplierPayments AS pay
                    WHERE pay.BusinessID = bank.BusinessID AND pay.BankID = bank.BankID AND pay.ChequeNumber IS NOT NULL
                    ORDER BY pay.CreatedAt DESC)
            FROM dbo.Banks AS bank
            WHERE bank.BusinessID = @business AND bank.IsActive = 1
            ORDER BY bank.BankName;
            """,
            central);
        Id(command, "@business", businessId);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            var last = NullableString(reader, 2);
            banks.Add(new
            {
                bankId = reader.GetGuid(0),
                name = reader.GetString(1),
                lastChequeNumber = last,
                nextChequeNumber = SupplierPaymentRules.NextChequeNumber(last),
            });
        }

        return banks;
    }

    // ------------------------------------------------------------------
    // الدفع
    // ------------------------------------------------------------------

    /// <summary>
    /// دفعة شيك لتاجر موزَّعة على فواتيره. كل شيء في معاملة مركزية واحدة: الدفعة وتوزيعها وقيد الدفتر (سالب).
    /// الجزء غير الموزَّع «على الحساب» يحتاج AllowOnAccount.
    /// </summary>
    public async Task<object> PayAsync(PosDeviceContext actor, PayRequest request, CancellationToken cancellationToken)
    {
        var key = PurchaseRules.SupplierKey(request.SupplierName);
        if (key.Length == 0) throw new PurchaseException("اختر التاجر.");
        if (request.ClientRequestId is not Guid requestId || requestId == Guid.Empty) throw new PurchaseException("طلب الدفع ناقص. أعد المحاولة.");
        if (request.BankId is not Guid bankId || bankId == Guid.Empty) throw new PurchaseException("اختر البنك.");

        var allocations = (request.Allocations ?? [])
            .Select(item => new PaymentAllocationInput(item.InvoiceId ?? Guid.Empty, item.Amount ?? 0m))
            .ToList();
        var payment = SupplierPaymentRules.Validate(
            request.Amount,
            request.ChequeNumber,
            request.PaymentDate,
            request.DueDate,
            request.ReceiverName,
            allocations,
            request.AllowOnAccount,
            DateOnly.FromDateTime(DateTime.UtcNow));

        await using var central = await OpenCentralAsync(cancellationToken);
        PaymentRow saved;
        var replay = false;
        try
        {
            await using var transaction = (SqlTransaction)await central.BeginTransactionAsync(IsolationLevel.Serializable, cancellationToken);
            await LockSupplierAsync(central, transaction, actor.BusinessId, key, cancellationToken);

            var existing = await FindByRequestAsync(central, transaction, actor.BusinessId, requestId, cancellationToken);
            if (existing is not null)
            {
                if (existing.SupplierKey != key)
                {
                    throw new PurchaseException("معرّف الطلب مستخدم لدفعة أخرى. أعد المحاولة.", StatusCodes.Status409Conflict);
                }

                saved = existing;
                replay = true;
            }
            else
            {
                var supplierName = await ReadSupplierNameAsync(central, transaction, actor.BusinessId, key, cancellationToken)
                    ?? throw new PurchaseException("لا توجد حركات لهذا التاجر.", StatusCodes.Status404NotFound);
                if (!await BankExistsAsync(central, transaction, actor.BusinessId, bankId, cancellationToken))
                {
                    throw new PurchaseException("البنك غير موجود. اختر بنكاً من القائمة.");
                }

                var balances = await InvoiceBalancesAsync(central, transaction, actor.BusinessId, key, payment.Allocations, cancellationToken);
                SupplierPaymentRules.CheckAllocations(payment.Allocations, balances);

                var paymentId = Guid.NewGuid();
                await InsertPaymentAsync(central, transaction, actor, paymentId, supplierName, key, bankId, requestId, payment, cancellationToken);
                foreach (var allocation in payment.Allocations)
                {
                    await using var insert = new SqlCommand(
                        "INSERT INTO dbo.SupplierPaymentAllocations (AllocationID, PaymentID, InvoiceID, Amount) VALUES (@id, @payment, @invoice, @amount);",
                        central,
                        transaction);
                    Id(insert, "@id", Guid.NewGuid());
                    Id(insert, "@payment", paymentId);
                    Id(insert, "@invoice", allocation.InvoiceId);
                    Money(insert, "@amount", allocation.Amount);
                    await insert.ExecuteNonQueryAsync(cancellationToken);
                }

                await InsertLedgerAsync(
                    central, transaction, actor, SupplierLedgerTypes.Payment, -payment.Amount, supplierName, key, paymentId, payment.PaymentDate, cancellationToken);
                saved = new PaymentRow(paymentId, supplierName, key, payment.Amount, SupplierPaymentStatuses.Active, payment.ChequeNumber);
            }

            await transaction.CommitAsync(cancellationToken);
        }
        catch (SqlException exception) when (exception.Number is 2601 or 2627 && exception.Message.Contains(ChequeIndex, StringComparison.Ordinal))
        {
            throw new PurchaseException("رقم الشيك مستخدم مع هذا البنك. اختر رقماً آخر.", StatusCodes.Status409Conflict);
        }
        catch (SqlException)
        {
            throw new PurchaseException(SaveFailed, StatusCodes.Status503ServiceUnavailable);
        }

        return new
        {
            paymentId = saved.PaymentId,
            replay,
            amount = saved.Amount,
            chequeNumber = saved.ChequeNumber,
            status = saved.Status,
            balance = await BalanceAsync(central, actor.BusinessId, key, cancellationToken),
        };
    }

    /// <summary>
    /// إلغاء دفعة: تُعلَّم «ملغاة» ولا تُحذف، ويُضاف قيد عكسي موجب بأسم المستخدم وسببه. تعود فواتيرها «غير مسدّدة» بحسب ما خُصِّص لها.
    /// </summary>
    public async Task<object> ReverseAsync(PosDeviceContext actor, Guid paymentId, ReverseRequest request, CancellationToken cancellationToken)
    {
        var reason = SupplierPaymentRules.CleanReason(request.Reason);
        var today = DateOnly.FromDateTime(DateTime.UtcNow);
        var date = request.Date ?? today;
        if (Math.Abs(date.DayNumber - today.DayNumber) > 2) throw new PurchaseException("تاريخ الإلغاء غير صالح.");

        await using var central = await OpenCentralAsync(cancellationToken);
        var key = (await ReadPaymentAsync(central, null, actor.BusinessId, paymentId, lockRow: false, cancellationToken))?.SupplierKey
            ?? throw new PurchaseException(PaymentNotFound, StatusCodes.Status404NotFound);
        try
        {
            await using var transaction = (SqlTransaction)await central.BeginTransactionAsync(IsolationLevel.Serializable, cancellationToken);
            await LockSupplierAsync(central, transaction, actor.BusinessId, key, cancellationToken);
            var row = await ReadPaymentAsync(central, transaction, actor.BusinessId, paymentId, lockRow: true, cancellationToken)
                ?? throw new PurchaseException(PaymentNotFound, StatusCodes.Status404NotFound);
            if (row.Status != SupplierPaymentStatuses.Active)
            {
                throw new PurchaseException("هذه الدفعة ملغاة مسبقاً.", StatusCodes.Status409Conflict);
            }

            await using (var update = new SqlCommand(
                """
                UPDATE dbo.SupplierPayments
                SET Status = N'Reversed', ReversedByName = @by, ReversedAt = SYSUTCDATETIME(), ReverseReason = @reason
                WHERE PaymentID = @id AND BusinessID = @business AND Status = N'Active';
                """,
                central,
                transaction))
            {
                Id(update, "@id", paymentId);
                Id(update, "@business", actor.BusinessId);
                Text(update, "@by", actor.DisplayName, 200);
                Text(update, "@reason", reason, SupplierPaymentRules.MaxReasonLength);
                if (await update.ExecuteNonQueryAsync(cancellationToken) != 1)
                {
                    throw new PurchaseException("هذه الدفعة ملغاة مسبقاً.", StatusCodes.Status409Conflict);
                }
            }

            await InsertLedgerAsync(
                central, transaction, actor, SupplierLedgerTypes.PaymentReversal, row.Amount, row.SupplierName, row.SupplierKey, paymentId, date, cancellationToken);
            await transaction.CommitAsync(cancellationToken);
        }
        catch (SqlException)
        {
            throw new PurchaseException(SaveFailed, StatusCodes.Status503ServiceUnavailable);
        }

        return new
        {
            paymentId,
            status = SupplierPaymentStatuses.Reversed,
            balance = await BalanceAsync(central, actor.BusinessId, key, cancellationToken),
        };
    }

    // ------------------------------------------------------------------
    // الأدوات
    // ------------------------------------------------------------------

    /// <summary>قفل تطبيقي واحد لكل تاجر داخل المعاملة: الدفع والإلغاء لتاجر واحد يتسلسلان، فلا تتجاوز دفعتان متبقي فاتورة.</summary>
    private static async Task LockSupplierAsync(SqlConnection central, SqlTransaction transaction, Guid businessId, string key, CancellationToken cancellationToken)
    {
        var resource = $"supplier-payments:{businessId:N}:{Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(key)))}";
        await using var command = new SqlCommand(
            "EXEC @result = sp_getapplock @Resource = @resource, @LockMode = N'Exclusive', @LockOwner = N'Transaction', @LockTimeout = 15000;",
            central,
            transaction);
        var result = command.Parameters.Add("@result", SqlDbType.Int);
        result.Direction = ParameterDirection.Output;
        Text(command, "@resource", resource, 255);
        await command.ExecuteNonQueryAsync(cancellationToken);
        if (result.Value is not int code || code < 0)
        {
            throw new PurchaseException("المركز مشغول بعملية أخرى لهذا التاجر. حاول بعد لحظات.", StatusCodes.Status409Conflict);
        }
    }

    private static async Task<PaymentRow?> FindByRequestAsync(SqlConnection central, SqlTransaction transaction, Guid businessId, Guid requestId, CancellationToken cancellationToken)
    {
        await using var command = new SqlCommand(
            """
            SELECT PaymentID, SupplierName, SupplierKey, Amount, Status, ChequeNumber
            FROM dbo.SupplierPayments
            WHERE BusinessID = @business AND ClientRequestID = @request;
            """,
            central,
            transaction);
        Id(command, "@business", businessId);
        Id(command, "@request", requestId);
        return await ReadRowAsync(command, cancellationToken);
    }

    private static async Task<PaymentRow?> ReadPaymentAsync(
        SqlConnection central,
        SqlTransaction? transaction,
        Guid businessId,
        Guid paymentId,
        bool lockRow,
        CancellationToken cancellationToken)
    {
        await using var command = new SqlCommand(
            $"""
            SELECT PaymentID, SupplierName, SupplierKey, Amount, Status, ChequeNumber
            FROM dbo.SupplierPayments {(lockRow ? "WITH (UPDLOCK, HOLDLOCK)" : "")}
            WHERE BusinessID = @business AND PaymentID = @id;
            """,
            central,
            transaction);
        Id(command, "@business", businessId);
        Id(command, "@id", paymentId);
        return await ReadRowAsync(command, cancellationToken);
    }

    private static async Task<PaymentRow?> ReadRowAsync(SqlCommand command, CancellationToken cancellationToken)
    {
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken)) return null;
        return new PaymentRow(
            reader.GetGuid(0),
            reader.GetString(1),
            reader.GetString(2),
            reader.GetDecimal(3),
            reader.GetString(4),
            NullableString(reader, 5));
    }

    private static async Task<string?> ReadSupplierNameAsync(SqlConnection central, SqlTransaction transaction, Guid businessId, string key, CancellationToken cancellationToken)
    {
        await using var command = new SqlCommand(
            """
            SELECT TOP (1) SupplierName FROM dbo.SupplierLedger
            WHERE BusinessID = @business AND SupplierKey = @key
            ORDER BY CreatedAt DESC;
            """,
            central,
            transaction);
        Id(command, "@business", businessId);
        Text(command, "@key", key, 200);
        return await command.ExecuteScalarAsync(cancellationToken) as string;
    }

    private static async Task<bool> BankExistsAsync(SqlConnection central, SqlTransaction transaction, Guid businessId, Guid bankId, CancellationToken cancellationToken)
    {
        await using var command = new SqlCommand(
            "SELECT 1 FROM dbo.Banks WHERE BankID = @bank AND BusinessID = @business AND IsActive = 1;",
            central,
            transaction);
        Id(command, "@bank", bankId);
        Id(command, "@business", businessId);
        return await command.ExecuteScalarAsync(cancellationToken) is not null;
    }

    /// <summary>الصافي في الدفتر وما خُصِّص من دفعات نشطة لكل فاتورة في التوزيع. فاتورة تاجر آخر ينتج إجماليها صفراً فتُرفض.</summary>
    private static async Task<Dictionary<Guid, InvoiceBalance>> InvoiceBalancesAsync(
        SqlConnection central,
        SqlTransaction transaction,
        Guid businessId,
        string key,
        IReadOnlyList<PaymentAllocationInput> allocations,
        CancellationToken cancellationToken)
    {
        var balances = new Dictionary<Guid, InvoiceBalance>();
        foreach (var allocation in allocations)
        {
            await using var command = new SqlCommand(
                """
                SELECT
                    (SELECT COALESCE(SUM(ledger.Amount), 0) FROM dbo.SupplierLedger AS ledger
                     WHERE ledger.BusinessID = @business AND ledger.SupplierKey = @key AND ledger.InvoiceID = @invoice),
                    (SELECT COALESCE(SUM(alloc.Amount), 0) FROM dbo.SupplierPaymentAllocations AS alloc
                     INNER JOIN dbo.SupplierPayments AS pay ON pay.PaymentID = alloc.PaymentID
                     WHERE pay.BusinessID = @business AND pay.Status = N'Active' AND alloc.InvoiceID = @invoice);
                """,
                central,
                transaction);
            Id(command, "@business", businessId);
            Text(command, "@key", key, 200);
            Id(command, "@invoice", allocation.InvoiceId);
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            if (await reader.ReadAsync(cancellationToken))
            {
                balances[allocation.InvoiceId] = new InvoiceBalance(allocation.InvoiceId, reader.GetDecimal(0), reader.GetDecimal(1));
            }
        }

        return balances;
    }

    private static async Task InsertPaymentAsync(
        SqlConnection central,
        SqlTransaction transaction,
        PosDeviceContext actor,
        Guid paymentId,
        string supplierName,
        string key,
        Guid bankId,
        Guid requestId,
        ValidatedPayment payment,
        CancellationToken cancellationToken)
    {
        await using var command = new SqlCommand(
            """
            INSERT INTO dbo.SupplierPayments
                (PaymentID, BusinessID, BranchID, SupplierName, SupplierKey, Method, Amount, PaymentDate, DueDate, BankID,
                 ChequeNumber, ReceiverName, Status, CreatedByName, ClientRequestID)
            VALUES (@id, @business, @branch, @supplier, @key, N'Cheque', @amount, @date, @due, @bank,
                    @cheque, @receiver, N'Active', @by, @request);
            """,
            central,
            transaction);
        Id(command, "@id", paymentId);
        Id(command, "@business", actor.BusinessId);
        Id(command, "@branch", actor.BranchId);
        Text(command, "@supplier", supplierName, 200);
        Text(command, "@key", key, 200);
        Money(command, "@amount", payment.Amount);
        command.Parameters.Add("@date", SqlDbType.Date).Value = payment.PaymentDate.ToDateTime(TimeOnly.MinValue);
        command.Parameters.Add("@due", SqlDbType.Date).Value = payment.DueDate.ToDateTime(TimeOnly.MinValue);
        Id(command, "@bank", bankId);
        Text(command, "@cheque", payment.ChequeNumber, SupplierPaymentRules.MaxChequeNumberLength);
        Text(command, "@receiver", payment.ReceiverName, SupplierPaymentRules.MaxReceiverLength);
        Text(command, "@by", actor.DisplayName, 200);
        Id(command, "@request", requestId);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    private static async Task InsertLedgerAsync(
        SqlConnection central,
        SqlTransaction transaction,
        PosDeviceContext actor,
        string entryType,
        decimal amount,
        string supplierName,
        string key,
        Guid paymentId,
        DateOnly entryDate,
        CancellationToken cancellationToken)
    {
        await using var command = new SqlCommand(
            """
            INSERT INTO dbo.SupplierLedger
                (EntryID, BusinessID, BranchID, SupplierName, SupplierKey, EntryType, Amount, PaymentMethod, EntryDate, CreatedByName, PaymentID)
            VALUES (@id, @business, @branch, @supplier, @key, @type, @amount, N'Cheque', @date, @by, @payment);
            """,
            central,
            transaction);
        Id(command, "@id", Guid.NewGuid());
        Id(command, "@business", actor.BusinessId);
        Id(command, "@branch", actor.BranchId);
        Text(command, "@supplier", supplierName, 200);
        Text(command, "@key", key, 200);
        Text(command, "@type", entryType, 20);
        Money(command, "@amount", amount);
        command.Parameters.Add("@date", SqlDbType.Date).Value = entryDate.ToDateTime(TimeOnly.MinValue);
        Text(command, "@by", actor.DisplayName, 200);
        Id(command, "@payment", paymentId);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    private static async Task<decimal> BalanceAsync(SqlConnection central, Guid businessId, string key, CancellationToken cancellationToken)
    {
        await using var command = new SqlCommand(
            "SELECT COALESCE(SUM(Amount), 0) FROM dbo.SupplierLedger WHERE BusinessID = @business AND SupplierKey = @key;",
            central);
        Id(command, "@business", businessId);
        Text(command, "@key", key, 200);
        return Convert.ToDecimal(await command.ExecuteScalarAsync(cancellationToken));
    }

    private async Task<SqlConnection> OpenCentralAsync(CancellationToken cancellationToken)
    {
        var central = await counting.OpenCentralAsync(cancellationToken)
            ?? throw new PurchaseException(CentralRequired, StatusCodes.Status503ServiceUnavailable);
        try
        {
            if (!await CentralStock.IsReadyAsync(central, null, cancellationToken))
            {
                throw new PurchaseException(CentralStock.NotReady, StatusCodes.Status503ServiceUnavailable);
            }

            await using var check = new SqlCommand(
                "SELECT CASE WHEN OBJECT_ID(N'dbo.SupplierPayments', N'U') IS NOT NULL AND COL_LENGTH(N'dbo.SupplierLedger', N'PaymentID') IS NOT NULL THEN 1 ELSE 0 END;",
                central);
            if (Convert.ToInt32(await check.ExecuteScalarAsync(cancellationToken)) != 1)
            {
                throw new PurchaseException(CentralNotUpdated, StatusCodes.Status503ServiceUnavailable);
            }

            return central;
        }
        catch
        {
            await central.DisposeAsync();
            throw;
        }
    }

    private static string? NullableString(SqlDataReader reader, int ordinal) => reader.IsDBNull(ordinal) ? null : reader.GetString(ordinal);

    private static DateTime Utc(DateTime value) => DateTime.SpecifyKind(value, DateTimeKind.Utc);

    private static void Id(SqlCommand command, string name, Guid value) =>
        command.Parameters.Add(name, SqlDbType.UniqueIdentifier).Value = value;

    private static void Text(SqlCommand command, string name, string? value, int size) =>
        command.Parameters.Add(name, SqlDbType.NVarChar, size).Value = (object?)value ?? DBNull.Value;

    private static void Money(SqlCommand command, string name, decimal value)
    {
        var parameter = command.Parameters.Add(name, SqlDbType.Decimal);
        parameter.Precision = 19;
        parameter.Scale = 4;
        parameter.Value = value;
    }
}
