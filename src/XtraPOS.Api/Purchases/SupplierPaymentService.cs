using System.Data;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Data.SqlClient;
using XtraPOS.Api.Inventory;
using XtraPOS.Api.Sales;
using XtraPOS.Api.Security;

namespace XtraPOS.Api.Purchases;

/// <summary>
/// «دفع التجار»، المرحلة 2: دفعات بشيك لتاجر مع توزيعها على فواتيره، وإلغاؤها بقيد عكسي.
/// تُكتب على المركز وحده في معاملة واحدة (لا صندوق صادر): رقم الشيك فريد لكل الفروع، ودفتر التاجر مصدر واحد.
/// المركز غير متاح = لا يُحفظ شيء. تكرار الطلب نفسه (ClientRequestId) يرجع الدفعة المحفوظة ولا يكررها.
/// دفعات المركز تتسلسل لكل تاجر بقفل تطبيقي، فلا تتجاوز دفعتان متزامنتان متبقي الفاتورة.
/// </summary>
public sealed class SupplierPaymentService(
    InventoryCountService counting,
    PurchaseService purchases,
    CashExpenseService expenses,
    CashExpenseReviewService expenseReview,
    CashTransferService transfers,
    CashSessionService sessions)
{
    private const string CentralRequired = "المركز غير متاح الآن. دفعات التجار تُسجَّل على المركز فقط، ولم يُحفظ شيء.";
    private const string CentralNotUpdated = "المركز لم يُحدَّث بعد لدفعات التجار (الترحيل 051). شغّل النسخة المحدثة على المركز.";
    private const string SaveFailed = "تعذر الحفظ على المركز. لم يُحفظ شيء.";
    private const string PaymentNotFound = "الدفعة غير موجودة.";
    private const string ChequeIndex = "UX_SupplierPayments_Cheque";
    private const string MethodsNotReady = "المركز لم يُحدَّث بعد للدفع النقدي والشيك الخارجي ودفاتر الشيكات (الترحيل 078). شغّل النسخة المحدثة على المركز.";
    public const string BookMissingCode = "cheque-book-missing";
    private static readonly HashSet<string> ImageTypes = new(StringComparer.OrdinalIgnoreCase) { "image/jpeg", "image/png", "image/webp" };

    // ------------------------------------------------------------------
    // العقود
    // ------------------------------------------------------------------

    public sealed class PayRequest
    {
        public Guid? ClientRequestId { get; set; }
        public string? SupplierName { get; set; }
        /// <summary>Cash / Cheque / ExternalCheque. الفارغ = شيك.</summary>
        public string? Method { get; set; }
        public Guid? BankId { get; set; }
        public string? ChequeNumber { get; set; }
        /// <summary>الشيك الخارجي: اسم البنك نصاً ومصدر الشيك.</summary>
        public string? ExternalBankName { get; set; }
        public string? ChequeSource { get; set; }
        /// <summary>نقدي «حوالة من نقطة»: تحويل وارد لهذه النقطة يُستلم أولاً ثم يُدفع للتاجر.</summary>
        public Guid? CashTransferId { get; set; }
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
        /// <summary>أول وآخر شيك في دفتر البنك الجديد (اختياري للتوافق، والواجهة تطلبه).</summary>
        public long? FirstNumber { get; set; }
        public long? LastNumber { get; set; }
    }

    public sealed class BookRequest
    {
        public long? FirstNumber { get; set; }
        public long? LastNumber { get; set; }
    }

    public sealed class ImageRequest
    {
        public string? ContentType { get; set; }
        /// <summary>الصورة base64 (بلا بادئة data:).</summary>
        public string? Data { get; set; }
    }

    private sealed record PaymentRow(Guid PaymentId, string SupplierName, string SupplierKey, decimal Amount, string Status, string? ChequeNumber)
    {
        public string Method { get; init; } = SupplierPaymentMethods.Cheque;
        public Guid? CashExpenseId { get; init; }
    }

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
        var hasMethods = await HasMethodsAsync(central, null, cancellationToken);
        await using (var command = new SqlCommand(
            $"""
            SELECT TOP (200) pay.PaymentID, pay.Amount, pay.PaymentDate, pay.DueDate, pay.ChequeNumber,
                   {(hasMethods ? "COALESCE(bank.BankName, pay.ExternalBankName)" : "bank.BankName")}, pay.ReceiverName,
                   pay.Status, pay.CreatedByName, pay.CreatedAt, pay.ReversedByName, pay.ReversedAt, pay.ReverseReason, pay.Method,
                   {(hasMethods ? "pay.ChequeSource, CASE WHEN img.PaymentID IS NULL THEN 0 ELSE 1 END" : "CAST(NULL AS nvarchar(200)), 0")}
            FROM dbo.SupplierPayments AS pay
            LEFT JOIN dbo.Banks AS bank ON bank.BankID = pay.BankID
            {(hasMethods ? "LEFT JOIN dbo.SupplierPaymentImages AS img ON img.PaymentID = pay.PaymentID" : "")}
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
                    chequeSource = NullableString(reader, 14),
                    hasImage = Convert.ToInt32(reader.GetValue(15)) == 1,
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

        if (request.FirstNumber is not null || request.LastNumber is not null)
        {
            await AddBookCoreAsync(central, actor, bankId, request.FirstNumber, request.LastNumber, cancellationToken);
        }

        return new { bankId, banks = await BanksAsync(central, actor.BusinessId, cancellationToken) };
    }

    /// <summary>إدخال دفتر شيكات لبنك: من رقم إلى رقم، بلا تداخل مع دفاتر البنك الأخرى.</summary>
    public async Task<object> AddBookAsync(PosDeviceContext actor, Guid bankId, BookRequest request, CancellationToken cancellationToken)
    {
        await using var central = await OpenCentralAsync(cancellationToken);
        await AddBookCoreAsync(central, actor, bankId, request.FirstNumber, request.LastNumber, cancellationToken);
        return new { bankId, banks = await BanksAsync(central, actor.BusinessId, cancellationToken) };
    }

    private static async Task AddBookCoreAsync(SqlConnection central, PosDeviceContext actor, Guid bankId, long? first, long? last, CancellationToken cancellationToken)
    {
        if (!await HasMethodsAsync(central, null, cancellationToken)) throw new PurchaseException(MethodsNotReady, StatusCodes.Status503ServiceUnavailable);
        try
        {
            await using var transaction = (SqlTransaction)await central.BeginTransactionAsync(IsolationLevel.Serializable, cancellationToken);
            await using (var check = new SqlCommand("SELECT 1 FROM dbo.Banks WHERE BankID = @bank AND BusinessID = @business;", central, transaction))
            {
                Id(check, "@bank", bankId);
                Id(check, "@business", actor.BusinessId);
                if (await check.ExecuteScalarAsync(cancellationToken) is null) throw new PurchaseException("البنك غير موجود. اختر بنكاً من القائمة.", StatusCodes.Status404NotFound);
            }

            var existing = await BooksAsync(central, transaction, actor.BusinessId, bankId, cancellationToken);
            var book = SupplierPaymentRules.ValidateBook(first, last, existing);
            await using (var insert = new SqlCommand(
                """
                INSERT INTO dbo.ChequeBooks (BookID, BusinessID, BankID, FirstNumber, LastNumber, CreatedByName)
                VALUES (@id, @business, @bank, @first, @last, @by);
                """,
                central,
                transaction))
            {
                Id(insert, "@id", Guid.NewGuid());
                Id(insert, "@business", actor.BusinessId);
                Id(insert, "@bank", bankId);
                insert.Parameters.Add("@first", SqlDbType.BigInt).Value = book.FirstNumber;
                insert.Parameters.Add("@last", SqlDbType.BigInt).Value = book.LastNumber;
                Text(insert, "@by", actor.DisplayName, 200);
                await insert.ExecuteNonQueryAsync(cancellationToken);
            }

            await transaction.CommitAsync(cancellationToken);
        }
        catch (SqlException)
        {
            throw new PurchaseException(SaveFailed, StatusCodes.Status503ServiceUnavailable);
        }
    }

    private static async Task<List<ChequeBookRange>> BooksAsync(SqlConnection central, SqlTransaction? transaction, Guid businessId, Guid bankId, CancellationToken cancellationToken)
    {
        var books = new List<ChequeBookRange>();
        await using var command = new SqlCommand(
            "SELECT FirstNumber, LastNumber FROM dbo.ChequeBooks WHERE BusinessID = @business AND BankID = @bank ORDER BY FirstNumber;",
            central,
            transaction);
        Id(command, "@business", businessId);
        Id(command, "@bank", bankId);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken)) books.Add(new ChequeBookRange(reader.GetInt64(0), reader.GetInt64(1)));
        return books;
    }

    /// <summary>هل المركز محدَّث بالترحيل 078 (طرق الدفع، الدفاتر، الصور)؟</summary>
    private static async Task<bool> HasMethodsAsync(SqlConnection central, SqlTransaction? transaction, CancellationToken cancellationToken)
    {
        await using var command = new SqlCommand(
            "SELECT CASE WHEN COL_LENGTH(N'dbo.SupplierPayments', N'ChequeSource') IS NOT NULL AND OBJECT_ID(N'dbo.ChequeBooks', N'U') IS NOT NULL AND OBJECT_ID(N'dbo.SupplierPaymentImages', N'U') IS NOT NULL THEN 1 ELSE 0 END;",
            central,
            transaction);
        return Convert.ToInt32(await command.ExecuteScalarAsync(cancellationToken)) == 1;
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
        var books = new Dictionary<Guid, List<ChequeBookRange>>();
        if (await HasMethodsAsync(central, null, cancellationToken))
        {
            await using var bookCommand = new SqlCommand(
                "SELECT BankID, FirstNumber, LastNumber FROM dbo.ChequeBooks WHERE BusinessID = @business ORDER BY FirstNumber;",
                central);
            Id(bookCommand, "@business", businessId);
            await using var bookReader = await bookCommand.ExecuteReaderAsync(cancellationToken);
            while (await bookReader.ReadAsync(cancellationToken))
            {
                var id = bookReader.GetGuid(0);
                if (!books.TryGetValue(id, out var list)) books[id] = list = [];
                list.Add(new ChequeBookRange(bookReader.GetInt64(1), bookReader.GetInt64(2)));
            }
        }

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
            var bankId = reader.GetGuid(0);
            var bankBooks = books.GetValueOrDefault(bankId) ?? [];
            banks.Add(new
            {
                bankId,
                name = reader.GetString(1),
                lastChequeNumber = last,
                nextChequeNumber = SupplierPaymentRules.SuggestCheque(last, bankBooks),
                books = bankBooks.Select(book => new { firstNumber = book.FirstNumber, lastNumber = book.LastNumber }).ToList(),
            });
        }

        return banks;
    }

    // ------------------------------------------------------------------
    // الدفع
    // ------------------------------------------------------------------

    /// <summary>
    /// دفعة لتاجر موزَّعة على فواتيره. كل شيء على المركز في معاملة واحدة: الدفعة وتوزيعها وقيد الدفتر (سالب).
    /// الجزء غير الموزَّع «على الحساب» يحتاج AllowOnAccount.
    /// - شيك: البنك من القائمة، ورقم الشيك داخل دفتر مسجَّل للبنك (وإلا رمز cheque-book-missing لتفتح الواجهة نافذة الدفتر).
    /// - شيك خارجي: بنك ورقم بلا قيود، ومصدر الشيك.
    /// - نقدي: يخرج من الجرار الحالي كصف «دفع تاجر» في CashExpenses بعد حفظ الدفعة على المركز. «حوالة من نقطة» تُستلم أولاً.
    /// </summary>
    public async Task<object> PayAsync(PosDeviceContext actor, PayRequest request, CancellationToken cancellationToken)
    {
        var key = PurchaseRules.SupplierKey(request.SupplierName);
        if (key.Length == 0) throw new PurchaseException("اختر التاجر.");
        if (request.ClientRequestId is not Guid requestId || requestId == Guid.Empty) throw new PurchaseException("طلب الدفع ناقص. أعد المحاولة.");
        var method = SupplierPaymentMethods.Normalize(request.Method);
        Guid? bankId = null;
        if (method == SupplierPaymentMethods.Cheque)
        {
            if (request.BankId is not Guid chosen || chosen == Guid.Empty) throw new PurchaseException("اختر البنك.");
            bankId = chosen;
        }

        var allocations = (request.Allocations ?? [])
            .Select(item => new PaymentAllocationInput(item.InvoiceId ?? Guid.Empty, item.Amount ?? 0m))
            .ToList();
        var payment = SupplierPaymentRules.Validate(
            method,
            request.Amount,
            request.ChequeNumber,
            request.PaymentDate,
            request.DueDate,
            request.ReceiverName,
            allocations,
            request.AllowOnAccount,
            DateOnly.FromDateTime(DateTime.UtcNow),
            request.ExternalBankName,
            request.ChequeSource);
        var cash = method == SupplierPaymentMethods.Cash;
        Guid? transferId = cash && request.CashTransferId is Guid transfer && transfer != Guid.Empty ? transfer : null;

        await using var central = await OpenCentralAsync(cancellationToken);
        var hasMethods = await HasMethodsAsync(central, null, cancellationToken);
        if (!hasMethods && method != SupplierPaymentMethods.Cheque) throw new PurchaseException(MethodsNotReady, StatusCodes.Status503ServiceUnavailable);
        if (cash)
        {
            await RequireDrawerAsync(cancellationToken);
            if (transferId is Guid incoming)
            {
                // «حوالة من نقطة»: يُستلم التحويل الوارد لهذه النقطة فيدخل الجرار، ثم تخرج الدفعة منه.
                try
                {
                    await transfers.AcceptAsync(actor, incoming, cancellationToken);
                }
                catch (CashTransferException exception)
                {
                    throw new PurchaseException($"تعذر استلام الحوالة: {exception.Message}", exception.StatusCode);
                }
            }
        }

        PaymentRow saved;
        var replay = false;
        try
        {
            await using var transaction = (SqlTransaction)await central.BeginTransactionAsync(IsolationLevel.Serializable, cancellationToken);
            await LockSupplierAsync(central, transaction, actor.BusinessId, key, cancellationToken);

            var existing = await FindByRequestAsync(central, transaction, actor.BusinessId, requestId, hasMethods, cancellationToken);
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
                if (bankId is Guid bank)
                {
                    var bankName = await BankNameAsync(central, transaction, actor.BusinessId, bank, cancellationToken)
                        ?? throw new PurchaseException("البنك غير موجود. اختر بنكاً من القائمة.");
                    if (hasMethods)
                    {
                        var books = await BooksAsync(central, transaction, actor.BusinessId, bank, cancellationToken);
                        var value = SupplierPaymentRules.ChequeValue(payment.ChequeNumber);
                        if (value is not long number || !books.Any(book => book.Contains(number)))
                        {
                            throw new PurchaseException(
                                $"الشيك رقم {payment.ChequeNumber} ليس من دفتر مسجَّل لبنك {bankName}. أدخل هذا الدفتر (أول وآخر شيك) ثم ادفع.",
                                StatusCodes.Status409Conflict) { Code = BookMissingCode };
                        }
                    }
                }

                var balances = await InvoiceBalancesAsync(central, transaction, actor.BusinessId, key, payment.Allocations, cancellationToken);
                SupplierPaymentRules.CheckAllocations(payment.Allocations, balances);

                var paymentId = Guid.NewGuid();
                Guid? expenseId = cash ? Guid.NewGuid() : null;
                await InsertPaymentAsync(central, transaction, actor, paymentId, supplierName, key, bankId, requestId, payment, hasMethods, expenseId, transferId, cancellationToken);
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
                    central, transaction, actor, SupplierLedgerTypes.Payment, -payment.Amount, supplierName, key, paymentId, payment.PaymentDate, method, cancellationToken);
                saved = new PaymentRow(paymentId, supplierName, key, payment.Amount, SupplierPaymentStatuses.Active, payment.ChequeNumber)
                {
                    Method = method,
                    CashExpenseId = expenseId,
                };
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

        if (saved.Method == SupplierPaymentMethods.Cash && saved.CashExpenseId is Guid drawerRow)
        {
            // بعد حفظ الدفعة على المركز: تخرج من الجرار الحالي. فشلها = إعادة «دفع» بالطلب نفسه تكمل الخصم ولا تكرر الدفعة.
            await TakeFromDrawerAsync(actor, drawerRow, saved, cancellationToken);
        }

        return new
        {
            paymentId = saved.PaymentId,
            replay,
            amount = saved.Amount,
            method = saved.Method,
            chequeNumber = saved.ChequeNumber,
            status = saved.Status,
            balance = await BalanceAsync(central, actor.BusinessId, key, cancellationToken),
        };
    }

    /// <summary>الدفع النقدي يحتاج جرار هذا الجهاز وقاعدة محدَّثة بوجهة «دفع تاجر».</summary>
    private async Task RequireDrawerAsync(CancellationToken cancellationToken)
    {
        try
        {
            await using var local = await expenses.OpenLocalAsync(cancellationToken);
            await using var command = new SqlCommand(
                "SELECT CASE WHEN OBJECT_ID(N'dbo.CashExpenses', N'U') IS NOT NULL AND EXISTS (SELECT 1 FROM dbo.CashExpenseDestinations WHERE DestinationID = @id) THEN 1 ELSE 0 END;",
                local);
            Id(command, "@id", CashExpenseService.SupplierPaymentDestinationId);
            if (Convert.ToInt32(await command.ExecuteScalarAsync(cancellationToken)) != 1)
            {
                throw new PurchaseException("قاعدة هذا الجهاز لم تُحدَّث بعد للدفع النقدي من الجرار. حدّث التطبيق ثم أعد المحاولة.", StatusCodes.Status409Conflict);
            }
        }
        catch (SqlException)
        {
            throw new PurchaseException("الدفع النقدي يخرج من جرار هذا الجهاز، وقاعدة الجهاز غير متاحة الآن. لم يُحفظ شيء.", StatusCodes.Status503ServiceUnavailable);
        }
        catch (InvalidOperationException)
        {
            throw new PurchaseException("الدفع النقدي يخرج من جرار هذا الجهاز، وهذا الجهاز بلا جرار. ادفع من جهاز نقطة بيع.", StatusCodes.Status409Conflict);
        }
    }

    /// <summary>صف «دفع تاجر» في CashExpenses على جلسة الجرار المفتوحة لهذا الجهاز. موجود مسبقاً = لا شيء.</summary>
    private async Task TakeFromDrawerAsync(PosDeviceContext actor, Guid expenseId, PaymentRow payment, CancellationToken cancellationToken)
    {
        try
        {
            var session = await sessions.EnsureOpenAsync(actor, cancellationToken);
            await using var local = await expenses.OpenLocalAsync(cancellationToken);
            var direct = XtraPOS.Api.CentralHost.CentralFollowerRoute.Current is not null;
            await using (var insert = new SqlCommand(
                """
                IF NOT EXISTS (SELECT 1 FROM dbo.CashExpenses WHERE ExpenseID = @id)
                    INSERT INTO dbo.CashExpenses
                        (ExpenseID, BusinessID, BranchID, POSStationID, DeviceID, CashSessionID, DestinationID, DestinationName,
                         Amount, Note, UserID, UserName, SpentAt, RelayedAt)
                    VALUES (@id, @business, @branch, @station, @device, @session, @destination, @destinationName,
                            @amount, @note, @user, @userName, SYSUTCDATETIME(), CASE WHEN @direct = 1 THEN SYSUTCDATETIME() END);
                """,
                local))
            {
                Id(insert, "@id", expenseId);
                Id(insert, "@business", actor.BusinessId);
                Id(insert, "@branch", actor.BranchId);
                Id(insert, "@station", actor.StationId);
                Id(insert, "@device", actor.DeviceId);
                Id(insert, "@session", session.CashSessionId);
                Id(insert, "@destination", CashExpenseService.SupplierPaymentDestinationId);
                Text(insert, "@destinationName", CashExpenseService.SupplierPaymentDestinationName, 100);
                Money(insert, "@amount", payment.Amount);
                var note = $"دفعة نقدية للتاجر {payment.SupplierName}";
                Text(insert, "@note", note.Length > CashExpenseService.MaxNoteLength ? note[..CashExpenseService.MaxNoteLength] : note, CashExpenseService.MaxNoteLength);
                Id(insert, "@user", actor.UserId);
                var userName = string.IsNullOrWhiteSpace(actor.DisplayName) ? "—" : actor.DisplayName.Trim();
                Text(insert, "@userName", userName.Length > 150 ? userName[..150] : userName, 150);
                insert.Parameters.Add("@direct", SqlDbType.Bit).Value = direct;
                await insert.ExecuteNonQueryAsync(cancellationToken);
            }

            if (!direct)
            {
                try
                {
                    await expenses.SynchronizeAsync(cancellationToken);
                }
                catch (SqlException)
                {
                    // الترحيل للمركز يُعاد في المزامنة التالية.
                }
            }
        }
        catch (Exception exception) when (exception is SqlException or InvalidOperationException or CashSessionException)
        {
            throw new PurchaseException(
                "سُجّلت الدفعة على المركز، لكن تعذر خصمها من الجرار. اضغط «دفع» مرة أخرى بنفس البيانات لإكمال الخصم (لن تتكرر الدفعة).",
                StatusCodes.Status503ServiceUnavailable);
        }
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
        var found = await ReadPaymentAsync(central, null, actor.BusinessId, paymentId, lockRow: false, cancellationToken)
            ?? throw new PurchaseException(PaymentNotFound, StatusCodes.Status404NotFound);
        var key = found.SupplierKey;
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
                central, transaction, actor, SupplierLedgerTypes.PaymentReversal, row.Amount, row.SupplierName, row.SupplierKey, paymentId, date, row.Method, cancellationToken);
            await transaction.CommitAsync(cancellationToken);
        }
        catch (SqlException)
        {
            throw new PurchaseException(SaveFailed, StatusCodes.Status503ServiceUnavailable);
        }

        // الدفعة النقدية: يعود مبلغها للجرار الذي خرجت منه (قيد عكس سالب على صف «دفع تاجر»).
        string? drawerWarning = null;
        if (found.Method == SupplierPaymentMethods.Cash && found.CashExpenseId is Guid expenseId)
        {
            try
            {
                await expenseReview.ReverseSupplierPaymentAsync(actor, expenseId, $"إلغاء دفعة تاجر: {reason}", cancellationToken);
            }
            catch (CashExpenseException exception) when (exception.StatusCode == StatusCodes.Status409Conflict && exception.Message.Contains("معكوسة مسبقاً", StringComparison.Ordinal))
            {
                // أُرجع المبلغ للجرار مسبقاً.
            }
            catch (Exception exception) when (exception is CashExpenseException or SqlException or InvalidOperationException)
            {
                drawerWarning = $"أُلغيت الدفعة، لكن تعذر إرجاع المبلغ للجرار الآن: {exception.Message}";
            }
        }

        return new
        {
            paymentId,
            status = SupplierPaymentStatuses.Reversed,
            drawerWarning,
            balance = await BalanceAsync(central, actor.BusinessId, key, cancellationToken),
        };
    }

    // ------------------------------------------------------------------
    // صورة الشيك
    // ------------------------------------------------------------------

    /// <summary>إضافة صورة للدفعة أو استبدال الحالية (تصوير من الموبايل أو رفع من الجهاز). اختيارية دائماً.</summary>
    public async Task<object> SetImageAsync(PosDeviceContext actor, Guid paymentId, ImageRequest request, CancellationToken cancellationToken)
    {
        var contentType = (request.ContentType ?? "").Trim().ToLowerInvariant();
        if (!ImageTypes.Contains(contentType)) throw new PurchaseException("الصورة يجب أن تكون JPG أو PNG أو WEBP.");
        byte[] data;
        try
        {
            data = Convert.FromBase64String(request.Data ?? "");
        }
        catch (FormatException)
        {
            throw new PurchaseException("ملف الصورة غير صالح.");
        }

        if (data.Length == 0) throw new PurchaseException("اختر صورة.");
        if (data.Length > SupplierPaymentRules.MaxImageBytes) throw new PurchaseException("الصورة كبيرة جداً (الحد 3 ميغابايت).");

        await using var central = await OpenCentralAsync(cancellationToken);
        if (!await HasMethodsAsync(central, null, cancellationToken)) throw new PurchaseException(MethodsNotReady, StatusCodes.Status503ServiceUnavailable);
        _ = await ReadPaymentAsync(central, null, actor.BusinessId, paymentId, lockRow: false, cancellationToken)
            ?? throw new PurchaseException(PaymentNotFound, StatusCodes.Status404NotFound);
        try
        {
            await using var command = new SqlCommand(
                """
                UPDATE dbo.SupplierPaymentImages
                SET ContentType = @type, ImageData = @data, UpdatedByName = @by, UpdatedAt = SYSUTCDATETIME()
                WHERE PaymentID = @id;
                IF @@ROWCOUNT = 0
                    INSERT INTO dbo.SupplierPaymentImages (PaymentID, ContentType, ImageData, UpdatedByName)
                    VALUES (@id, @type, @data, @by);
                """,
                central);
            Id(command, "@id", paymentId);
            Text(command, "@type", contentType, 50);
            command.Parameters.Add("@data", SqlDbType.VarBinary, -1).Value = data;
            Text(command, "@by", actor.DisplayName, 200);
            await command.ExecuteNonQueryAsync(cancellationToken);
        }
        catch (SqlException)
        {
            throw new PurchaseException(SaveFailed, StatusCodes.Status503ServiceUnavailable);
        }

        return new { paymentId, hasImage = true };
    }

    public async Task<(byte[] Data, string ContentType)?> GetImageAsync(PosDeviceContext actor, Guid paymentId, CancellationToken cancellationToken)
    {
        await using var central = await OpenCentralAsync(cancellationToken);
        if (!await HasMethodsAsync(central, null, cancellationToken)) return null;
        await using var command = new SqlCommand(
            """
            SELECT img.ImageData, img.ContentType
            FROM dbo.SupplierPaymentImages AS img
            INNER JOIN dbo.SupplierPayments AS pay ON pay.PaymentID = img.PaymentID
            WHERE img.PaymentID = @id AND pay.BusinessID = @business;
            """,
            central);
        Id(command, "@id", paymentId);
        Id(command, "@business", actor.BusinessId);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken)) return null;
        return ((byte[])reader.GetValue(0), reader.GetString(1));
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

    private static async Task<PaymentRow?> FindByRequestAsync(SqlConnection central, SqlTransaction transaction, Guid businessId, Guid requestId, bool hasMethods, CancellationToken cancellationToken)
    {
        await using var command = new SqlCommand(
            $"""
            SELECT PaymentID, SupplierName, SupplierKey, Amount, Status, ChequeNumber, Method,
                   {(hasMethods ? "CashExpenseID" : "CAST(NULL AS uniqueidentifier)")}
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
        var hasMethods = await HasMethodsAsync(central, transaction, cancellationToken);
        await using var command = new SqlCommand(
            $"""
            SELECT PaymentID, SupplierName, SupplierKey, Amount, Status, ChequeNumber, Method,
                   {(hasMethods ? "CashExpenseID" : "CAST(NULL AS uniqueidentifier)")}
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
            NullableString(reader, 5))
        {
            Method = reader.GetString(6),
            CashExpenseId = reader.IsDBNull(7) ? null : reader.GetGuid(7),
        };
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

    private static async Task<string?> BankNameAsync(SqlConnection central, SqlTransaction transaction, Guid businessId, Guid bankId, CancellationToken cancellationToken)
    {
        await using var command = new SqlCommand(
            "SELECT BankName FROM dbo.Banks WHERE BankID = @bank AND BusinessID = @business AND IsActive = 1;",
            central,
            transaction);
        Id(command, "@bank", bankId);
        Id(command, "@business", businessId);
        return await command.ExecuteScalarAsync(cancellationToken) as string;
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
        Guid? bankId,
        Guid requestId,
        ValidatedPayment payment,
        bool hasMethods,
        Guid? cashExpenseId,
        Guid? cashTransferId,
        CancellationToken cancellationToken)
    {
        await using var command = new SqlCommand(
            hasMethods
                ? """
                  INSERT INTO dbo.SupplierPayments
                      (PaymentID, BusinessID, BranchID, SupplierName, SupplierKey, Method, Amount, PaymentDate, DueDate, BankID,
                       ChequeNumber, ReceiverName, Status, CreatedByName, ClientRequestID,
                       ExternalBankName, ChequeSource, CashExpenseID, CashTransferID, StationID)
                  VALUES (@id, @business, @branch, @supplier, @key, @method, @amount, @date, @due, @bank,
                          @cheque, @receiver, N'Active', @by, @request,
                          @externalBank, @source, @expense, @transfer, @station);
                  """
                : """
                  INSERT INTO dbo.SupplierPayments
                      (PaymentID, BusinessID, BranchID, SupplierName, SupplierKey, Method, Amount, PaymentDate, DueDate, BankID,
                       ChequeNumber, ReceiverName, Status, CreatedByName, ClientRequestID)
                  VALUES (@id, @business, @branch, @supplier, @key, @method, @amount, @date, @due, @bank,
                          @cheque, @receiver, N'Active', @by, @request);
                  """,
            central,
            transaction);
        Text(command, "@method", payment.Method, 20);
        if (hasMethods)
        {
            Text(command, "@externalBank", payment.ExternalBankName, SupplierPaymentRules.MaxBankNameLength);
            Text(command, "@source", payment.ChequeSource, SupplierPaymentRules.MaxSourceLength);
            command.Parameters.Add("@expense", SqlDbType.UniqueIdentifier).Value = (object?)cashExpenseId ?? DBNull.Value;
            command.Parameters.Add("@transfer", SqlDbType.UniqueIdentifier).Value = (object?)cashTransferId ?? DBNull.Value;
            command.Parameters.Add("@station", SqlDbType.UniqueIdentifier).Value = payment.Method == SupplierPaymentMethods.Cash ? actor.StationId : DBNull.Value;
        }

        Id(command, "@id", paymentId);
        Id(command, "@business", actor.BusinessId);
        Id(command, "@branch", actor.BranchId);
        Text(command, "@supplier", supplierName, 200);
        Text(command, "@key", key, 200);
        Money(command, "@amount", payment.Amount);
        command.Parameters.Add("@date", SqlDbType.Date).Value = payment.PaymentDate.ToDateTime(TimeOnly.MinValue);
        command.Parameters.Add("@due", SqlDbType.Date).Value = payment.DueDate is DateOnly due ? due.ToDateTime(TimeOnly.MinValue) : DBNull.Value;
        command.Parameters.Add("@bank", SqlDbType.UniqueIdentifier).Value = (object?)bankId ?? DBNull.Value;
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
        string method,
        CancellationToken cancellationToken)
    {
        await using var command = new SqlCommand(
            """
            INSERT INTO dbo.SupplierLedger
                (EntryID, BusinessID, BranchID, SupplierName, SupplierKey, EntryType, Amount, PaymentMethod, EntryDate, CreatedByName, PaymentID)
            VALUES (@id, @business, @branch, @supplier, @key, @type, @amount, @method, @date, @by, @payment);
            """,
            central,
            transaction);
        Text(command, "@method", method, 20);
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
