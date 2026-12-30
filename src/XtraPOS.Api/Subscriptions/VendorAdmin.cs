using Microsoft.Extensions.Options;
using XtraPOS.Api.Platform;

namespace XtraPOS.Api.Subscriptions;

public sealed record MoneyTotal(string Currency, long AmountMinor, int Count);
public sealed record VendorDashboard(int Active, int Unused, int Expired, int NearExpiry, int Suspended, IReadOnlyList<MoneyTotal> Month, IReadOnlyList<MoneyTotal> Year, IReadOnlyDictionary<string, int> Payments, int WaitingLicense, int OpenAlerts, int PendingJobs);
public sealed record VendorPayment(Guid PaymentId, Guid OrderId, long OrderNumber, string OrderType, string OrderStatus, string CompanyName, string? Phone, long AmountMinor, string Currency, string Status, string? ProviderStatus, string? ReviewReason, string Reference, DateTime CreatedAt, DateTime? PaidAt, string? FulfillmentError);
public sealed record AdminAlertView(string AlertKey, string Message, DateTime CreatedAt);
public sealed record AuditEntry(long AuditId, DateTime OccurredAt, string Actor, string Action, string? TargetId, string? Reason, string? BeforeJson, string? AfterJson, string? Address);
public sealed record LedgerEntry(long EntryId, DateTime OccurredAt, string EntryType, long? OrderNumber, long? AmountMinor, string? Currency, string Actor, string? Detail);
public sealed record ReadinessItem(string Key, string Title, bool Ready);

/// <summary>ما يراه المالك: الأرقام، المدفوعات، التنبيهات، السجلان، وجاهزية الربط.</summary>
public sealed class VendorAdminService(PlatformDatabase platform, PortalCatalog catalog, IPaymentProvider payments, PortalOidcService oidc, PortalOtpService otp, IOptions<SubscriptionOptions> options)
{
    public async Task<VendorDashboard> DashboardAsync(CancellationToken cancellationToken)
    {
        await using var connection = await platform.OpenAsync(cancellationToken);
        var counts = (await PortalSql.FirstAsync(connection, null,
            """
            DECLARE @today date = CONVERT(date, SYSUTCDATETIME());
            SELECT
                (SELECT COUNT(*) FROM dbo.Licenses WHERE SuspendedAt IS NULL AND ActivatedAt IS NOT NULL AND (ExpiresAt IS NULL OR ExpiresAt >= @today)),
                (SELECT COUNT(*) FROM dbo.Licenses WHERE SuspendedAt IS NULL AND ActivatedAt IS NULL AND (ExpiresAt IS NULL OR ExpiresAt >= @today)),
                (SELECT COUNT(*) FROM dbo.Licenses WHERE SuspendedAt IS NULL AND ExpiresAt < @today),
                (SELECT COUNT(*) FROM dbo.Licenses WHERE SuspendedAt IS NULL AND ExpiresAt BETWEEN @today AND DATEADD(DAY, 30, @today)),
                (SELECT COUNT(*) FROM dbo.Licenses WHERE SuspendedAt IS NOT NULL),
                (SELECT COUNT(*) FROM dbo.SubscriptionOrders WHERE Status = N'Paid'),
                (SELECT COUNT(*) FROM dbo.AdminAlerts WHERE ResolvedAt IS NULL),
                (SELECT COUNT(*) FROM dbo.PlatformJobs WHERE Status = N'Waiting');
            """,
            row => Enumerable.Range(0, 8).Select(row.GetInt32).ToArray(), cancellationToken))!;
        // الإيراد = المدفوع المؤكد ناقص المسترد (المسترد يخرج من الحالة Paid).
        async Task<IReadOnlyList<MoneyTotal>> Revenue(string part) => await PortalSql.QueryAsync(connection, null,
            $"SELECT Currency, SUM(AmountMinor), COUNT(*) FROM dbo.SubscriptionPayments WHERE Status IN (N'Paid', N'RefundPending', N'Disputed') AND ReviewReason IS NULL AND PaidAt >= DATEFROMPARTS(YEAR(SYSUTCDATETIME()), {part}, 1) GROUP BY Currency ORDER BY Currency;",
            row => new MoneyTotal(row.GetString(0), row.GetInt64(1), row.GetInt32(2)), cancellationToken);
        var statuses = await PortalSql.QueryAsync(connection, null,
            "SELECT Status, COUNT(*) FROM dbo.SubscriptionPayments WHERE CreatedAt >= DATEADD(DAY, -30, SYSUTCDATETIME()) OR Status IN (N'Review', N'RefundPending', N'Disputed') GROUP BY Status;",
            row => (row.GetString(0), row.GetInt32(1)), cancellationToken);
        return new VendorDashboard(counts[0], counts[1], counts[2], counts[3], counts[4],
            await Revenue("MONTH(SYSUTCDATETIME())"), await Revenue("1"), statuses.ToDictionary(item => item.Item1, item => item.Item2), counts[5], counts[6], counts[7]);
    }

    public async Task<IReadOnlyList<VendorPayment>> PaymentsAsync(string? status, CancellationToken cancellationToken)
    {
        await using var connection = await platform.OpenAsync(cancellationToken);
        return await PortalSql.QueryAsync(connection, null,
            """
            SELECT TOP (300) payment.PaymentID, item.OrderID, item.OrderNumber, item.OrderType, item.Status, item.CompanyName,
                   (SELECT Subject FROM dbo.PortalIdentities WHERE AccountID = item.AccountID AND Provider = N'Phone'),
                   payment.AmountMinor, payment.Currency, payment.Status, payment.ProviderStatus, payment.ReviewReason, payment.Reference, payment.CreatedAt, payment.PaidAt, item.FulfillmentError
            FROM dbo.SubscriptionPayments AS payment JOIN dbo.SubscriptionOrders AS item ON item.OrderID = payment.OrderID
            WHERE @status IS NULL OR payment.Status = @status OR (@status = N'Pending' AND payment.Status = N'Created')
            ORDER BY payment.CreatedAt DESC;
            """,
            row => new VendorPayment(row.GetGuid(0), row.GetGuid(1), row.GetInt64(2), row.GetString(3), row.GetString(4), row.GetString(5), row.Text(6) is string phone ? PortalPhone.Local(phone) : null,
                row.GetInt64(7), row.GetString(8), row.GetString(9), row.Text(10), row.Text(11), row.GetString(12), row.Time(13), row.TimeOrNull(14), row.Text(15)),
            cancellationToken, ("status", string.IsNullOrWhiteSpace(status) ? null : status));
    }

    public async Task<IReadOnlyList<AdminAlertView>> AlertsAsync(CancellationToken cancellationToken)
    {
        await using var connection = await platform.OpenAsync(cancellationToken);
        return await PortalSql.QueryAsync(connection, null, "SELECT TOP (200) AlertKey, Message, CreatedAt FROM dbo.AdminAlerts WHERE ResolvedAt IS NULL ORDER BY CreatedAt DESC;",
            row => new AdminAlertView(row.GetString(0), row.GetString(1), row.Time(2)), cancellationToken);
    }

    public async Task ResolveAlertAsync(string key, Actor actor, CancellationToken cancellationToken)
    {
        await using var connection = await platform.OpenAsync(cancellationToken);
        if (await PortalSql.ExecuteAsync(connection, null, "UPDATE dbo.AdminAlerts SET ResolvedAt = SYSUTCDATETIME() WHERE AlertKey = @key AND ResolvedAt IS NULL;", cancellationToken, ("key", key)) > 0)
        {
            await AdminLog.WriteAsync(connection, null, actor, "AlertResolved", PortalSql.Clip(key, 100), null, null, null, cancellationToken);
        }
    }

    public async Task<IReadOnlyList<AuditEntry>> AuditAsync(CancellationToken cancellationToken)
    {
        await using var connection = await platform.OpenAsync(cancellationToken);
        return await PortalSql.QueryAsync(connection, null, "SELECT TOP (300) AuditID, OccurredAt, Actor, Action, TargetID, Reason, BeforeJson, AfterJson, Address FROM dbo.AdminAudit ORDER BY AuditID DESC;",
            row => new AuditEntry(row.GetInt64(0), row.Time(1), row.GetString(2), row.GetString(3), row.Text(4), row.Text(5), row.Text(6), row.Text(7), row.Text(8)), cancellationToken);
    }

    public async Task<IReadOnlyList<LedgerEntry>> LedgerAsync(CancellationToken cancellationToken)
    {
        await using var connection = await platform.OpenAsync(cancellationToken);
        return await PortalSql.QueryAsync(connection, null,
            """
            SELECT TOP (300) entry.EntryID, entry.OccurredAt, entry.EntryType, item.OrderNumber, entry.AmountMinor, entry.Currency, entry.Actor, entry.Detail
            FROM dbo.FinancialLedger AS entry LEFT JOIN dbo.SubscriptionOrders AS item ON item.OrderID = entry.OrderID ORDER BY entry.EntryID DESC;
            """,
            row => new LedgerEntry(row.GetInt64(0), row.Time(1), row.GetString(2), row.IsDBNull(3) ? null : row.GetInt64(3), row.IsDBNull(4) ? null : row.GetInt64(4), row.Text(5), row.GetString(6), row.Text(7)), cancellationToken);
    }

    /// <summary>ما الناقص قبل فتح البيع. لا تُعرض قيم الإعداد ولا أسرارها، بل هل هي موجودة فقط.</summary>
    public async Task<IReadOnlyList<ReadinessItem>> ReadinessAsync(bool ownerHasPasskey, CancellationToken cancellationToken)
    {
        var settings = options.Value;
        var messaging = settings.Messaging;
        return
        [
            new("portal", "فتح البوابة للعملاء", settings.Enabled),
            new("plans", "باقة واحدة على الأقل للبيع", (await catalog.PlansAsync(cancellationToken)).Any(plan => plan.IsActive)),
            new("payments", "مفتاح الدفع من لحظة", payments.IsConfigured),
            new("otp", "رمز التحقق (واتساب وSMS)", otp.Channels.Count > 0),
            new("google", "الدخول عبر Google", oidc.Providers.Contains("Google")),
            new("apple", "الدخول عبر Apple", oidc.Providers.Contains("Apple")),
            new("central", "خادم قواعد الباقات المركزية", settings.CentralHosting.IsConfigured),
            new("messages", "رسائل التذكير للعملاء", !string.IsNullOrWhiteSpace(messaging.SmsFrom) || !string.IsNullOrWhiteSpace(messaging.WhatsAppFrom) || !string.IsNullOrWhiteSpace(messaging.SmtpHost)),
            new("adminMail", "تنبيهات الإدارة بالبريد", !string.IsNullOrWhiteSpace(settings.AdminEmail) && !string.IsNullOrWhiteSpace(messaging.SmtpHost)),
            new("passkey", "مفتاح حماية لحساب المالك", ownerHasPasskey),
        ];
    }
}
