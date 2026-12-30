using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Data.SqlClient;
using XtraPOS.Api.Platform;

namespace XtraPOS.Api.Subscriptions;

public enum WebhookResult { Accepted, Forged, Malformed }

/// <summary>
/// الحماية المالية: لا يصبح طلب مدفوعاً إلا بجواب مباشر من مزود الدفع. عنوان الصفحة والإشعار الوارد مجرد
/// تنبيه للسؤال، لا دليل دفع. كل تغيير حالة في معاملة واحدة مع سجله المالي ومهمة إصدار الترخيص.
/// </summary>
public sealed class PortalPaymentService(PlatformDatabase platform, IPaymentProvider payments, SubscriptionEnvironment environment, PlatformJobs jobs, ILogger<PortalPaymentService> logger)
{
    public const int MaxWebhookBytes = 64 * 1024;

    private sealed record PaymentRow(Guid PaymentId, Guid OrderId, long Amount, string Currency, string Status, DateTime CreatedAt, string OrderStatus, string OrderType, Guid AccountId, string Company, Guid? Salesperson);

    // ---------------------------------------------------------------- الإشعار الوارد

    /// <summary>يُحفظ الإشعار الموقّع ومهمته في معاملة واحدة، ثم يُؤكد استلامه. المكرر يُقبل بلا أثر.</summary>
    public async Task<WebhookResult> ReceiveAsync(byte[] body, string? signature, string? address, CancellationToken cancellationToken)
    {
        if (!payments.IsAuthentic(body, signature)) return WebhookResult.Forged;
        string type;
        string? reference;
        try
        {
            using var document = JsonDocument.Parse(body);
            type = PortalSql.Clip(LahzaPaymentProvider.Text(document.RootElement, "event"), 60) ?? "";
            var data = document.RootElement.ValueKind == JsonValueKind.Object && document.RootElement.TryGetProperty("data", out var found) ? found : default;
            reference = PortalSql.Clip(LahzaPaymentProvider.Text(data, type.StartsWith("refund.", StringComparison.Ordinal) ? "transaction_reference" : "reference"), 100)
                ?? PortalSql.Clip(LahzaPaymentProvider.Text(data, "reference"), 100);
        }
        catch (JsonException)
        {
            return WebhookResult.Malformed;
        }

        if (type.Length == 0) return WebhookResult.Malformed;
        var hash = SHA256.HashData(body);
        await using var connection = await platform.OpenAsync(cancellationToken);
        await using var transaction = (SqlTransaction)await connection.BeginTransactionAsync(cancellationToken);
        var added = await PortalSql.ExecuteAsync(connection, transaction,
            """
            INSERT INTO dbo.PaymentInbox (PayloadHash, EventType, Reference, Payload, Address)
            SELECT @hash, @type, @reference, @payload, @address
            WHERE NOT EXISTS (SELECT 1 FROM dbo.PaymentInbox WITH (UPDLOCK, HOLDLOCK) WHERE PayloadHash = @hash);
            """,
            cancellationToken, ("hash", hash), ("type", type), ("reference", reference), ("payload", Encoding.UTF8.GetString(body)), ("address", address));
        if (added > 0 && reference is not null)
        {
            await PlatformJobs.EnqueueAsync(connection, transaction, type.StartsWith("refund.", StringComparison.Ordinal) ? PlatformJobs.RefundCheck : PlatformJobs.PaymentCheck,
                "webhook:" + Convert.ToHexString(hash), new { reference }, cancellationToken);
        }

        await transaction.CommitAsync(cancellationToken);
        if (added > 0) jobs.Wake();
        return WebhookResult.Accepted;
    }

    // ---------------------------------------------------------------- التحقق المباشر

    /// <summary>يسأل المزود عن المرجع ويطبّق النتيجة. آمن للتكرار والتزامن. يرمي PaymentProviderException إن تعذر السؤال.</summary>
    public async Task ProcessAsync(string reference, CancellationToken cancellationToken)
    {
        await using var connection = await platform.OpenAsync(cancellationToken);
        var known = await PortalSql.FirstAsync(connection, null, "SELECT PaymentID, AmountMinor, Currency, OrderID, CreatedAt FROM dbo.SubscriptionPayments WHERE Reference = @reference;",
            row => new { Id = row.GetGuid(0), Expected = new ExpectedPayment(reference, row.GetInt64(1), row.GetString(2), row.GetGuid(3)), Created = row.Time(4) }, cancellationToken, ("reference", reference));
        if (known is null)
        {
            // معاملة ليست من طلباتنا (حساب التاجر قد يُستعمل لغير البوابة).
            return;
        }

        var actual = await payments.VerifyAsync(reference, cancellationToken);
        var now = DateTime.UtcNow;
        if (actual is null)
        {
            await PortalSql.ExecuteAsync(connection, null, "UPDATE dbo.SubscriptionPayments SET CheckedAt = @now, NextCheckAt = @next WHERE PaymentID = @id AND Status IN (N'Created', N'Pending', N'Failed');",
                cancellationToken, ("now", now), ("next", PaymentRules.NextCheck(known.Created, now)), ("id", known.Id));
            return;
        }

        var (verdict, reason) = PaymentRules.Decide(known.Expected, actual, environment.PaymentDomain);
        try
        {
            await ApplyAsync(connection, reference, known.Expected.OrderId, actual, verdict, reason, actual.TransactionId, cancellationToken);
        }
        catch (SqlException exception) when (PortalSql.IsDuplicate(exception))
        {
            // رقم المعاملة نفسه مسجل لدفعة أخرى: معاملة قديمة لا تُحسب مرتين.
            await ApplyAsync(connection, reference, known.Expected.OrderId, actual, PaymentVerdict.Review, $"TRANSACTION_REUSED {actual.TransactionId}", null, cancellationToken);
        }
    }

    private async Task ApplyAsync(SqlConnection connection, string reference, Guid orderId, ProviderTransaction actual, PaymentVerdict verdict, string? reason, string? transactionId, CancellationToken cancellationToken)
    {
        await using var transaction = (SqlTransaction)await connection.BeginTransactionAsync(cancellationToken);
        await PortalSql.LockAsync(connection, transaction, $"portal-order:{orderId}", cancellationToken);
        var payment = (await PortalSql.FirstAsync(connection, transaction,
            """
            SELECT payment.PaymentID, payment.OrderID, payment.AmountMinor, payment.Currency, payment.Status, payment.CreatedAt, item.Status, item.OrderType, item.AccountID, item.CompanyName, item.SalespersonID
            FROM dbo.SubscriptionPayments AS payment JOIN dbo.SubscriptionOrders AS item ON item.OrderID = payment.OrderID WHERE payment.Reference = @reference;
            """,
            row => new PaymentRow(row.GetGuid(0), row.GetGuid(1), row.GetInt64(2), row.GetString(3), row.GetString(4), row.Time(5), row.GetString(6), row.GetString(7), row.GetGuid(8), row.GetString(9), row.Id(10)),
            cancellationToken, ("reference", reference)))!;
        var now = DateTime.UtcNow;
        if (payment.Status is not ("Created" or "Pending" or "Failed"))
        {
            if (payment.Status == "Paid" && verdict == PaymentVerdict.Failed)
            {
                await PlatformJobs.AlertAsync(connection, transaction, $"reversed:{reference}", $"الدفعة {reference} كانت ناجحة وأصبحت عند المزود «{PortalSql.Clip(actual.Status, 40)}». راجعها.", cancellationToken);
            }

            await transaction.CommitAsync(cancellationToken);
            return;
        }

        if (verdict == PaymentVerdict.Paid && payment.OrderStatus != "AwaitingPayment")
        {
            (verdict, reason) = (PaymentVerdict.Review, "DUPLICATE");
        }

        var status = verdict.ToString();
        var settled = verdict is PaymentVerdict.Paid or PaymentVerdict.Review;
        await PortalSql.ExecuteAsync(connection, transaction,
            """
            UPDATE dbo.SubscriptionPayments SET Status = @status, ProviderStatus = @provider, ReviewReason = @reason, CheckedAt = @now, NextCheckAt = @next,
                ProviderTransactionID = CASE WHEN @settled = 1 THEN @transaction ELSE ProviderTransactionID END,
                PaidAt = CASE WHEN @settled = 1 THEN @now ELSE PaidAt END
            WHERE PaymentID = @id;
            """,
            cancellationToken, ("status", status), ("provider", PortalSql.Clip(actual.Status, 200)), ("reason", PortalSql.Clip(reason, 300)), ("now", now),
            ("next", settled ? null : PaymentRules.NextCheck(payment.CreatedAt, now)), ("settled", settled ? 1 : 0), ("transaction", PortalSql.Clip(transactionId, 60)), ("id", payment.PaymentId));

        switch (verdict)
        {
            case PaymentVerdict.Paid:
                await MarkOrderPaidAsync(connection, transaction, payment, "provider", $"{payments.Name} {transactionId}", cancellationToken);
                break;
            case PaymentVerdict.Review:
                await AdminLog.LedgerAsync(connection, transaction, "PaymentReview", payment.OrderId, payment.PaymentId, actual.AmountMinor, payment.Currency, "provider", $"{reason} — {transactionId}", cancellationToken);
                await PlatformJobs.AlertAsync(connection, transaction, $"review:{reference}", $"دفعة تحتاج إلى مراجعة: {reference} ({reason}). لم يصدر بها ترخيص.", cancellationToken);
                logger.LogWarning("Payment {Reference} needs review: {Reason}.", reference, reason);
                break;
            case PaymentVerdict.Failed when payment.Status != "Failed":
                await AdminLog.LedgerAsync(connection, transaction, "PaymentFailed", payment.OrderId, payment.PaymentId, payment.Amount, payment.Currency, "provider", PortalSql.Clip(actual.Status, 40), cancellationToken);
                // رسالة للعميل عند الرفض الفعلي فقط، لا عند الإلغاء أو الانتهاء.
                if (string.Equals(actual.Status, "failed", StringComparison.OrdinalIgnoreCase))
                {
                    await PortalNotifier.AddAsync(connection, transaction, payment.AccountId, $"failed:{payment.OrderId}", PortalNotifier.PaymentFailed, payment.Company, null, cancellationToken);
                }

                break;
        }

        await transaction.CommitAsync(cancellationToken);
        if (verdict == PaymentVerdict.Paid) jobs.Wake();
    }

    private static async Task MarkOrderPaidAsync(SqlConnection connection, SqlTransaction transaction, PaymentRow payment, string actor, string detail, CancellationToken cancellationToken)
    {
        await PortalSql.ExecuteAsync(connection, transaction, "UPDATE dbo.SubscriptionOrders SET Status = N'Paid', PaidAt = SYSUTCDATETIME() WHERE OrderID = @id AND Status = N'AwaitingPayment';",
            cancellationToken, ("id", payment.OrderId));
        await AdminLog.LedgerAsync(connection, transaction, "PaymentConfirmed", payment.OrderId, payment.PaymentId, payment.Amount, payment.Currency, actor, detail, cancellationToken);
        if (payment.OrderType == PricingRules.New && payment.Salesperson is Guid seller)
        {
            await PortalSql.ExecuteAsync(connection, transaction,
                """
                INSERT INTO dbo.SalesCommissions (OrderID, SalespersonID, BasisPoints, AmountMinor, Currency, Status)
                SELECT @order, VendorUserID, CommissionBasisPoints, @amount * CommissionBasisPoints / 10000, @currency, N'Due'
                FROM dbo.VendorUsers WHERE VendorUserID = @seller AND CommissionBasisPoints > 0;
                """,
                cancellationToken, ("order", payment.OrderId), ("amount", payment.Amount), ("currency", payment.Currency), ("seller", seller));
        }

        await PlatformJobs.EnqueueAsync(connection, transaction, PlatformJobs.Fulfill, $"fulfill:{payment.OrderId}", new { orderId = payment.OrderId }, cancellationToken);
    }

    /// <summary>«تحقق الآن» من صفحة المالك.</summary>
    public async Task CheckNowAsync(Guid paymentId, CancellationToken cancellationToken)
    {
        string? reference;
        await using (var connection = await platform.OpenAsync(cancellationToken))
        {
            reference = await PortalSql.ScalarAsync<string>(connection, null, "SELECT Reference FROM dbo.SubscriptionPayments WHERE PaymentID = @id;", cancellationToken, ("id", paymentId));
        }

        if (reference is null) throw Missing();
        await CheckRefundAsync(reference, cancellationToken);
        await ProcessAsync(reference, cancellationToken);
    }

    // ---------------------------------------------------------------- الفحص الدوري والمطابقة

    /// <summary>كل دفعة حان وقت السؤال عنها. فشل واحدة لا يوقف الباقي.</summary>
    public async Task CheckDueAsync(CancellationToken cancellationToken)
    {
        if (!payments.IsConfigured) return;
        await using var connection = await platform.OpenAsync(cancellationToken);
        var due = await PortalSql.QueryAsync(connection, null,
            """
            WITH due AS (SELECT TOP (50) * FROM dbo.SubscriptionPayments WITH (UPDLOCK, READPAST, ROWLOCK) WHERE NextCheckAt <= SYSUTCDATETIME() ORDER BY NextCheckAt)
            UPDATE due SET NextCheckAt = DATEADD(MINUTE, 5, SYSUTCDATETIME()) OUTPUT inserted.Reference, inserted.Status;
            """,
            row => (Reference: row.GetString(0), Refund: row.GetString(1) == "RefundPending"), cancellationToken);
        foreach (var (reference, refund) in due)
        {
            try
            {
                if (refund) await CheckRefundAsync(reference, cancellationToken);
                else await ProcessAsync(reference, cancellationToken);
            }
            catch (PaymentProviderException exception)
            {
                logger.LogWarning("Payment {Reference} could not be checked: {Error}.", reference, exception.Message);
            }
        }
    }

    /// <summary>
    /// مطابقة يومية مع كشف المزود: ناجح عنده وغير محسوم عندنا ← يُتحقق منه الآن؛ ناجح عنده ولا نعرفه، أو عندنا وليس عنده ← تنبيه.
    /// </summary>
    public async Task ReconcileAsync(DateTime from, CancellationToken cancellationToken)
    {
        var now = DateTime.UtcNow;
        var remote = (await payments.ListSuccessfulAsync(from, cancellationToken))
            .Where(item => item.Reference?.StartsWith("VP-", StringComparison.Ordinal) == true).Select(item => item.Reference!).ToHashSet(StringComparer.Ordinal);
        await using var connection = await platform.OpenAsync(cancellationToken);
        var local = (await PortalSql.QueryAsync(connection, null,
            "SELECT Reference, Status, CreatedAt FROM dbo.SubscriptionPayments WHERE CreatedAt >= DATEADD(DAY, -30, @from);",
            row => (Reference: row.GetString(0), Status: row.GetString(1), Created: row.Time(2)), cancellationToken, ("from", from)))
            .ToDictionary(item => item.Reference, StringComparer.Ordinal);
        foreach (var reference in remote)
        {
            if (!local.TryGetValue(reference, out var row))
            {
                await PlatformJobs.AlertAsync(connection, null, $"unknown:{reference}", $"دفعة ناجحة عند المزود بلا طلب عندنا: {reference}.", cancellationToken);
            }
            else if (row.Status is "Created" or "Pending" or "Failed")
            {
                await ProcessAsync(reference, cancellationToken);
            }
        }

        foreach (var row in local.Values.Where(item => item.Status == "Paid" && item.Created > from && item.Created < now.AddHours(-1) && !remote.Contains(item.Reference)))
        {
            await PlatformJobs.AlertAsync(connection, null, $"missing:{row.Reference}", $"الدفعة {row.Reference} ناجحة عندنا ولا تظهر في كشف المزود.", cancellationToken);
        }
    }

    // ---------------------------------------------------------------- المراجعة والاسترداد (المالك، بحماية إضافية)

    private Task<PaymentRow?> LockedAsync(SqlConnection connection, SqlTransaction transaction, Guid paymentId, CancellationToken cancellationToken) =>
        PortalSql.FirstAsync(connection, transaction,
            """
            SELECT payment.PaymentID, payment.OrderID, payment.AmountMinor, payment.Currency, payment.Status, payment.CreatedAt, item.Status, item.OrderType, item.AccountID, item.CompanyName, item.SalespersonID
            FROM dbo.SubscriptionPayments AS payment WITH (UPDLOCK, HOLDLOCK) JOIN dbo.SubscriptionOrders AS item WITH (UPDLOCK, HOLDLOCK) ON item.OrderID = payment.OrderID WHERE payment.PaymentID = @id;
            """,
            row => new PaymentRow(row.GetGuid(0), row.GetGuid(1), row.GetInt64(2), row.GetString(3), row.GetString(4), row.Time(5), row.GetString(6), row.GetString(7), row.GetGuid(8), row.GetString(9), row.Id(10)),
            cancellationToken, ("id", paymentId));

    /// <summary>قبول المالك دفعة موقوفة للمراجعة (اختلاف مبلغ مثلاً). المكررة أو المستعملة لا تُقبل: تُسترد.</summary>
    public async Task AcceptReviewAsync(Guid paymentId, string? reason, Actor actor, CancellationToken cancellationToken)
    {
        Require(reason);
        await using var connection = await platform.OpenAsync(cancellationToken);
        await using var transaction = (SqlTransaction)await connection.BeginTransactionAsync(cancellationToken);
        var payment = await LockedAsync(connection, transaction, paymentId, cancellationToken) ?? throw Missing();
        if (payment.Status != "Review" || payment.OrderStatus != "AwaitingPayment") throw new PlatformException("لا يمكن قبول هذه الدفعة: الطلب مدفوع أصلاً أو الدفعة ليست للمراجعة.", StatusCodes.Status409Conflict);
        var transactionId = await PortalSql.ScalarAsync<string>(connection, transaction, "SELECT ProviderTransactionID FROM dbo.SubscriptionPayments WHERE PaymentID = @id;", cancellationToken, ("id", paymentId));
        if (transactionId is null) throw new PlatformException("هذه المعاملة مستعملة في دفعة أخرى أو بلا رقم، فلا تُقبل.", StatusCodes.Status409Conflict);
        await PortalSql.ExecuteAsync(connection, transaction, "UPDATE dbo.SubscriptionPayments SET Status = N'Paid', ReviewReason = NULL WHERE PaymentID = @id;", cancellationToken, ("id", paymentId));
        await MarkOrderPaidAsync(connection, transaction, payment, actor.Name, "accepted after review: " + reason, cancellationToken);
        await AdminLog.WriteAsync(connection, transaction, actor, "PaymentAccepted", paymentId.ToString(), reason, new { payment.Status }, new { Status = "Paid" }, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        jobs.Wake();
    }

    public async Task SetDisputedAsync(Guid paymentId, bool disputed, string? reason, Actor actor, CancellationToken cancellationToken)
    {
        Require(reason);
        await using var connection = await platform.OpenAsync(cancellationToken);
        await using var transaction = (SqlTransaction)await connection.BeginTransactionAsync(cancellationToken);
        var payment = await LockedAsync(connection, transaction, paymentId, cancellationToken) ?? throw Missing();
        var (from, to) = disputed ? ("Paid", "Disputed") : ("Disputed", "Paid");
        if (payment.Status != from) throw new PlatformException("حالة الدفعة لا تسمح بذلك.", StatusCodes.Status409Conflict);
        await PortalSql.ExecuteAsync(connection, transaction, "UPDATE dbo.SubscriptionPayments SET Status = @status WHERE PaymentID = @id;", cancellationToken, ("status", to), ("id", paymentId));
        await AdminLog.LedgerAsync(connection, transaction, disputed ? "DisputeOpened" : "DisputeClosed", payment.OrderId, paymentId, payment.Amount, payment.Currency, actor.Name, reason, cancellationToken);
        await AdminLog.WriteAsync(connection, transaction, actor, disputed ? "DisputeOpened" : "DisputeClosed", paymentId.ToString(), reason, new { Status = from }, new { Status = to }, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
    }

    /// <summary>
    /// استرداد كامل المبلغ. الحالة «قيد الاسترداد» تُحفظ قبل الاتصال بالمزود، فلا يُرسل الطلب مرتين؛
    /// وإن انقطع الاتصال تبقى كذلك ويُسأل المزود عن النتيجة دورياً.
    /// </summary>
    public async Task RefundAsync(Guid paymentId, string? reason, Actor actor, CancellationToken cancellationToken)
    {
        Require(reason);
        if (!payments.IsConfigured) throw new PlatformException("مزود الدفع غير مُعدّ.", StatusCodes.Status503ServiceUnavailable);
        await using var connection = await platform.OpenAsync(cancellationToken);
        PaymentRow payment;
        string reference;
        await using (var transaction = (SqlTransaction)await connection.BeginTransactionAsync(cancellationToken))
        {
            payment = await LockedAsync(connection, transaction, paymentId, cancellationToken) ?? throw Missing();
            if (payment.Status is not ("Paid" or "Review" or "Disputed")) throw new PlatformException("حالة الدفعة لا تسمح بالاسترداد.", StatusCodes.Status409Conflict);
            if (payment.Status != "Review" && payment.OrderStatus == "Paid") throw new PlatformException("الترخيص قيد الإصدار الآن. أعد المحاولة بعد اكتماله.", StatusCodes.Status409Conflict);
            reference = await PortalSql.ScalarAsync<string>(connection, transaction, "SELECT Reference FROM dbo.SubscriptionPayments WHERE PaymentID = @id AND ProviderTransactionID IS NOT NULL;", cancellationToken, ("id", paymentId))
                ?? throw new PlatformException("لا رقم معاملة لهذه الدفعة. نفّذ الاسترداد من لوحة المزود.", StatusCodes.Status409Conflict);
            await PortalSql.ExecuteAsync(connection, transaction, "UPDATE dbo.SubscriptionPayments SET Status = N'RefundPending', NextCheckAt = DATEADD(MINUTE, 2, SYSUTCDATETIME()) WHERE PaymentID = @id;", cancellationToken, ("id", paymentId));
            await AdminLog.LedgerAsync(connection, transaction, "RefundRequested", payment.OrderId, paymentId, -payment.Amount, payment.Currency, actor.Name, reason, cancellationToken);
            await AdminLog.WriteAsync(connection, transaction, actor, "RefundRequested", paymentId.ToString(), reason, new { payment.Status }, new { Status = "RefundPending" }, cancellationToken);
            await transaction.CommitAsync(cancellationToken);
        }

        try
        {
            await payments.RefundAsync(reference, payment.Amount, payment.Currency, cancellationToken);
        }
        catch (PaymentProviderException exception) when (exception.Rejected)
        {
            await PortalSql.ExecuteAsync(connection, null, "UPDATE dbo.SubscriptionPayments SET Status = @status, NextCheckAt = NULL WHERE PaymentID = @id AND Status = N'RefundPending';", cancellationToken, ("status", payment.Status), ("id", paymentId));
            await AdminLog.LedgerAsync(connection, null, "RefundRejected", payment.OrderId, paymentId, null, payment.Currency, "provider", exception.Message, cancellationToken);
            throw new PlatformException("رفض مزود الدفع طلب الاسترداد. لم يُسترد شيء.", StatusCodes.Status502BadGateway);
        }
        catch (PaymentProviderException)
        {
            // النتيجة مجهولة: تبقى «قيد الاسترداد» ويُتحقق منها دورياً.
        }
    }

    public async Task CheckRefundAsync(string reference, CancellationToken cancellationToken)
    {
        await using var connection = await platform.OpenAsync(cancellationToken);
        var pending = await PortalSql.FirstAsync(connection, null,
            "SELECT PaymentID, ReviewReason FROM dbo.SubscriptionPayments WHERE Reference = @reference AND Status = N'RefundPending';",
            row => new { Id = row.GetGuid(0), Review = !row.IsDBNull(1) }, cancellationToken, ("reference", reference));
        if (pending is null) return;
        var status = (await payments.RefundStatusAsync(reference, cancellationToken))?.ToLowerInvariant();
        await using var transaction = (SqlTransaction)await connection.BeginTransactionAsync(cancellationToken);
        var payment = await LockedAsync(connection, transaction, pending.Id, cancellationToken);
        if (payment is not { Status: "RefundPending" }) return;
        if (status is "processed" or "success")
        {
            await PortalSql.ExecuteAsync(connection, transaction, "UPDATE dbo.SubscriptionPayments SET Status = N'Refunded', NextCheckAt = NULL WHERE PaymentID = @id;", cancellationToken, ("id", payment.PaymentId));
            if (!pending.Review)
            {
                await PortalSql.ExecuteAsync(connection, transaction,
                    "UPDATE dbo.SubscriptionOrders SET Status = N'Refunded' WHERE OrderID = @id; UPDATE dbo.SalesCommissions SET Status = N'Reversed' WHERE OrderID = @id;",
                    cancellationToken, ("id", payment.OrderId));
            }

            await AdminLog.LedgerAsync(connection, transaction, "RefundConfirmed", payment.OrderId, payment.PaymentId, -payment.Amount, payment.Currency, "provider", null, cancellationToken);
        }
        else if (status == "failed")
        {
            await PortalSql.ExecuteAsync(connection, transaction, "UPDATE dbo.SubscriptionPayments SET Status = @status, NextCheckAt = NULL WHERE PaymentID = @id;",
                cancellationToken, ("status", pending.Review ? "Review" : "Paid"), ("id", payment.PaymentId));
            await AdminLog.LedgerAsync(connection, transaction, "RefundFailed", payment.OrderId, payment.PaymentId, null, payment.Currency, "provider", null, cancellationToken);
            await PlatformJobs.AlertAsync(connection, transaction, $"refund-failed:{reference}:{DateTime.UtcNow:yyyyMMdd}", $"فشل استرداد الدفعة {reference} عند المزود.", cancellationToken);
        }
        else
        {
            await PortalSql.ExecuteAsync(connection, transaction, "UPDATE dbo.SubscriptionPayments SET NextCheckAt = DATEADD(HOUR, 1, SYSUTCDATETIME()) WHERE PaymentID = @id;", cancellationToken, ("id", payment.PaymentId));
            if (status is null)
            {
                await PlatformJobs.AlertAsync(connection, transaction, $"refund-unknown:{reference}", $"لا يظهر عند المزود طلب استرداد للدفعة {reference}. تأكد من لوحة المزود.", cancellationToken);
            }
        }

        await transaction.CommitAsync(cancellationToken);
    }

    private static void Require(string? reason)
    {
        if (string.IsNullOrWhiteSpace(reason) || reason.Trim().Length < 3) throw new PlatformException("اكتب سبب العملية.");
    }

    private static PlatformException Missing() => new("الدفعة غير موجودة.", StatusCodes.Status404NotFound);
}
