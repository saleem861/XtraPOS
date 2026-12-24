using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Options;
using XtraPOS.Api.Platform;

namespace XtraPOS.Api.Subscriptions;

public sealed record OrderInput(
    string? OrderType, Guid? PlanId, Guid? SubscriptionId, int Branches, int Devices, bool WithSetup, string? OfferCode,
    string? CompanyName, string? Email, string? SalesLink, Guid IdempotencyKey, long ExpectedAmountMinor, string? ExpectedCurrency);

public sealed record CheckoutTicket(Guid OrderId, long OrderNumber, string CheckoutUrl);

public sealed record OrderView(
    Guid OrderId, long OrderNumber, string OrderType, string Status, string? PaymentStatus, string CompanyName, string PlanNameAr, string PlanNameEn,
    int Branches, int Devices, int Months, long AmountMinor, string Currency, Quote Quote, DateTime CreatedAt, DateTime? PaidAt, Guid? SubscriptionId, bool CanPay, bool Delayed);

/// <summary>الطلب وجلسة الدفع. السعر من الخادم وحده، ولقطة الباقة والسعر تُحفظ في الطلب.</summary>
public sealed class PortalOrderService(
    PlatformDatabase platform,
    IPaymentProvider payments,
    IOptions<SubscriptionOptions> options)
{
    public static readonly TimeSpan OrderLifetime = TimeSpan.FromHours(24);
    private const int OpenOrdersPerDay = 20;

    private sealed record Subject(Plan Plan, string CompanyName, Guid? SubscriptionId);

    public async Task<Quote> QuoteAsync(Guid accountId, OrderInput input, CancellationToken cancellationToken)
    {
        await using var connection = await platform.OpenAsync(cancellationToken);
        return (await PriceAsync(connection, null, accountId, input, cancellationToken)).Quote;
    }

    public async Task<CheckoutTicket> CreateAsync(Guid accountId, OrderInput input, CancellationToken cancellationToken)
    {
        if (!payments.IsConfigured) throw new PortalException("PAYMENTS_OFF", StatusCodes.Status503ServiceUnavailable);
        if (input.IdempotencyKey == Guid.Empty) throw new PortalException("NOT_FOUND");
        await using var connection = await platform.OpenAsync(cancellationToken);
        var existing = await PortalSql.ScalarAsync<Guid?>(connection, null, "SELECT OrderID FROM dbo.SubscriptionOrders WHERE AccountID = @account AND IdempotencyKey = @key;",
            cancellationToken, ("account", accountId), ("key", input.IdempotencyKey));
        if (existing is Guid known) return await PayAsync(accountId, known, cancellationToken);

        var email = PortalAccountService.NormalizeEmail(input.Email);
        if (email is not null)
        {
            await PortalSql.ExecuteAsync(connection, null, "UPDATE dbo.PortalAccounts SET Email = @email WHERE AccountID = @id AND Email IS NULL;", cancellationToken, ("email", email), ("id", accountId));
        }

        email ??= await PortalSql.ScalarAsync<string>(connection, null, "SELECT Email FROM dbo.PortalAccounts WHERE AccountID = @id;", cancellationToken, ("id", accountId));
        if (email is null && payments.EmailRequired) throw new PortalException("EMAIL_REQUIRED");

        var orderId = Guid.NewGuid();
        await using (var transaction = (SqlTransaction)await connection.BeginTransactionAsync(cancellationToken))
        {
            await PortalSql.LockAsync(connection, transaction, $"portal-orders:{accountId}", cancellationToken);
            var (subject, quote) = await PriceAsync(connection, transaction, accountId, input, cancellationToken);
            if (quote.TotalMinor <= 0) throw new PortalException("NOTHING_TO_PAY");
            if (quote.TotalMinor != input.ExpectedAmountMinor || !string.Equals(quote.Currency, input.ExpectedCurrency, StringComparison.Ordinal))
            {
                throw new PortalException("PRICE_CHANGED", StatusCodes.Status409Conflict, new { quote });
            }

            if (await PortalSql.ScalarAsync<int>(connection, transaction,
                    "SELECT COUNT(*) FROM dbo.SubscriptionOrders WHERE AccountID = @account AND Status = N'AwaitingPayment' AND CreatedAt > DATEADD(DAY, -1, SYSUTCDATETIME());",
                    cancellationToken, ("account", accountId)) >= OpenOrdersPerDay)
            {
                throw new PortalException("TOO_MANY", StatusCodes.Status429TooManyRequests);
            }

            var lead = await LeadAsync(connection, transaction, input.SalesLink, cancellationToken);
            Guid? salesperson = null;
            if (quote.OrderType == PricingRules.New)
            {
                salesperson = lead?.Salesperson ?? await PortalSql.ScalarAsync<Guid?>(connection, transaction, "SELECT SalespersonID FROM dbo.PortalAccounts WHERE AccountID = @id;", cancellationToken, ("id", accountId));
            }

            try
            {
                await PortalSql.ExecuteAsync(connection, transaction,
                    """
                    INSERT INTO dbo.SubscriptionOrders
                        (OrderID, AccountID, IdempotencyKey, OrderType, SubscriptionID, PlanID, PlanSnapshot, QuoteSnapshot, CompanyName, Kind, Branches, Devices, Months, AmountMinor, Currency, SalespersonID, LeadID, Status)
                    VALUES
                        (@id, @account, @key, @type, @subscription, @plan, @planJson, @quoteJson, @company, @kind, @branches, @devices, @months, @amount, @currency, @sales, @lead, N'AwaitingPayment');
                    """,
                    cancellationToken,
                    ("id", orderId), ("account", accountId), ("key", input.IdempotencyKey), ("type", quote.OrderType), ("subscription", subject.SubscriptionId), ("plan", subject.Plan.PlanId),
                    ("planJson", AdminLog.Serialize(subject.Plan)), ("quoteJson", AdminLog.Serialize(quote)), ("company", subject.CompanyName), ("kind", subject.Plan.Kind),
                    ("branches", quote.Branches), ("devices", quote.Devices), ("months", quote.Months), ("amount", quote.TotalMinor), ("currency", quote.Currency), ("sales", salesperson), ("lead", lead?.LeadId));
            }
            catch (SqlException exception) when (PortalSql.IsDuplicate(exception))
            {
                await transaction.RollbackAsync(cancellationToken);
                var other = await PortalSql.ScalarAsync<Guid?>(connection, null, "SELECT OrderID FROM dbo.SubscriptionOrders WHERE AccountID = @account AND IdempotencyKey = @key;",
                    cancellationToken, ("account", accountId), ("key", input.IdempotencyKey));
                return await PayAsync(accountId, other!.Value, cancellationToken);
            }

            if (lead is not null)
            {
                await PortalSql.ExecuteAsync(connection, transaction,
                    """
                    UPDATE dbo.SalesLeads SET AccountID = @account WHERE LeadID = @lead AND AccountID IS NULL;
                    UPDATE dbo.PortalAccounts SET SalespersonID = @sales WHERE AccountID = @account AND SalespersonID IS NULL;
                    """,
                    cancellationToken, ("account", accountId), ("lead", lead.LeadId), ("sales", lead.Salesperson));
            }

            await AdminLog.LedgerAsync(connection, transaction, "OrderCreated", orderId, null, quote.TotalMinor, quote.Currency, "customer", quote.OrderType, cancellationToken);
            await transaction.CommitAsync(cancellationToken);
        }

        return await PayAsync(accountId, orderId, cancellationToken);
    }

    /// <summary>
    /// صفحة الدفع لطلب قائم. جلسة مفتوحة صالحة تُعاد نفسها؛ وإلا تُنشأ جلسة جديدة بمرجع جديد للطلب نفسه.
    /// تكرار الضغط لا ينشئ طلباً ثانياً، ودفعتان لطلب واحد لا تصدران ترخيصين (PortalPaymentService).
    /// </summary>
    public async Task<CheckoutTicket> PayAsync(Guid accountId, Guid orderId, CancellationToken cancellationToken)
    {
        if (!payments.IsConfigured) throw new PortalException("PAYMENTS_OFF", StatusCodes.Status503ServiceUnavailable);
        await using var connection = await platform.OpenAsync(cancellationToken);
        var paymentId = Guid.NewGuid();
        string reference;
        long orderNumber, amount;
        string currency;
        await using (var transaction = (SqlTransaction)await connection.BeginTransactionAsync(cancellationToken))
        {
            await PortalSql.LockAsync(connection, transaction, $"portal-order:{orderId}", cancellationToken);
            var order = await PortalSql.FirstAsync(connection, transaction,
                "SELECT OrderNumber, Status, AmountMinor, Currency, CreatedAt FROM dbo.SubscriptionOrders WHERE OrderID = @id AND AccountID = @account;",
                row => new { Number = row.GetInt64(0), Status = row.GetString(1), Amount = row.GetInt64(2), Currency = row.GetString(3), Created = row.Time(4) },
                cancellationToken, ("id", orderId), ("account", accountId)) ?? throw new PortalException("NOT_FOUND", StatusCodes.Status404NotFound);
            if (order.Status != "AwaitingPayment") throw new PortalException("ORDER_PAID", StatusCodes.Status409Conflict, new { orderId });
            if (DateTime.UtcNow - order.Created > OrderLifetime) throw new PortalException("ORDER_EXPIRED", StatusCodes.Status409Conflict);
            (orderNumber, amount, currency) = (order.Number, order.Amount, order.Currency);
            var open = await PortalSql.FirstAsync(connection, transaction,
                "SELECT TOP (1) CheckoutUrl FROM dbo.SubscriptionPayments WHERE OrderID = @id AND Status = N'Pending' AND CheckoutUrl IS NOT NULL ORDER BY CreatedAt DESC;",
                row => row.GetString(0), cancellationToken, ("id", orderId));
            if (open is not null) return new CheckoutTicket(orderId, orderNumber, open);
            if (await PortalSql.ScalarAsync<int>(connection, transaction, "SELECT COUNT(*) FROM dbo.SubscriptionPayments WHERE OrderID = @id AND Status = N'Review';", cancellationToken, ("id", orderId)) > 0)
            {
                // دفعة ناجحة تنتظر مراجعة: لا يُطلب من العميل الدفع مرة أخرى.
                throw new PortalException("ORDER_PAID", StatusCodes.Status409Conflict, new { orderId });
            }

            reference = $"VP-{orderNumber}-{Convert.ToHexString(RandomNumberGenerator.GetBytes(6))}";
            await PortalSql.ExecuteAsync(connection, transaction,
                """
                INSERT INTO dbo.SubscriptionPayments (PaymentID, OrderID, Provider, Reference, AmountMinor, Currency, Status, NextCheckAt)
                VALUES (@id, @order, @provider, @reference, @amount, @currency, N'Created', DATEADD(MINUTE, 3, SYSUTCDATETIME()));
                """,
                cancellationToken, ("id", paymentId), ("order", orderId), ("provider", payments.Name), ("reference", reference), ("amount", amount), ("currency", currency));
            await transaction.CommitAsync(cancellationToken);
        }

        var contact = (await PortalSql.FirstAsync(connection, null,
            "SELECT Email, (SELECT Subject FROM dbo.PortalIdentities WHERE AccountID = @id AND Provider = N'Phone') FROM dbo.PortalAccounts WHERE AccountID = @id;",
            row => new { Email = row.Text(0), Phone = row.Text(1) }, cancellationToken, ("id", accountId)))!;
        var callback = $"{options.Value.PublicOrigin.TrimEnd('/')}/account?order={orderId}";
        string url;
        try
        {
            url = await payments.CreateCheckoutAsync(new CheckoutRequest(reference, amount, currency, contact.Email, contact.Phone, callback, orderId, orderNumber), cancellationToken);
        }
        catch (PaymentProviderException exception)
        {
            await PortalSql.ExecuteAsync(connection, null, "UPDATE dbo.SubscriptionPayments SET Status = N'Failed', ProviderStatus = @error WHERE PaymentID = @id AND Status = N'Created';",
                cancellationToken, ("error", PortalSql.Clip("initialize: " + exception.Message, 200)), ("id", paymentId));
            throw new PortalException("PAYMENT_PROVIDER", StatusCodes.Status502BadGateway);
        }

        await PortalSql.ExecuteAsync(connection, null, "UPDATE dbo.SubscriptionPayments SET Status = N'Pending', CheckoutUrl = @url WHERE PaymentID = @id AND Status = N'Created';",
            cancellationToken, ("url", url), ("id", paymentId));
        return new CheckoutTicket(orderId, orderNumber, url);
    }

    public async Task<IReadOnlyList<OrderView>> ListAsync(Guid accountId, Guid? orderId, CancellationToken cancellationToken)
    {
        await using var connection = await platform.OpenAsync(cancellationToken);
        return await PortalSql.QueryAsync(connection, null,
            """
            SELECT TOP (100) item.OrderID, item.OrderNumber, item.OrderType, item.Status, payment.Status, item.CompanyName, item.PlanSnapshot,
                   item.Branches, item.Devices, item.Months, item.AmountMinor, item.Currency, item.QuoteSnapshot, item.CreatedAt, item.PaidAt, item.SubscriptionID, item.FulfillmentError
            FROM dbo.SubscriptionOrders AS item
            OUTER APPLY (SELECT TOP (1) Status FROM dbo.SubscriptionPayments WHERE OrderID = item.OrderID
                         ORDER BY CASE Status WHEN N'Paid' THEN 0 WHEN N'Review' THEN 1 WHEN N'RefundPending' THEN 1 WHEN N'Disputed' THEN 1 WHEN N'Refunded' THEN 1 ELSE 2 END, CreatedAt DESC) AS payment
            WHERE item.AccountID = @account AND (@order IS NULL OR item.OrderID = @order)
            ORDER BY item.OrderNumber DESC;
            """,
            row =>
            {
                var plan = JsonSerializer.Deserialize<Plan>(row.GetString(6))!;
                var status = row.GetString(3);
                var paymentStatus = row.Text(4);
                return new OrderView(row.GetGuid(0), row.GetInt64(1), row.GetString(2), status, paymentStatus, row.GetString(5), plan.NameAr, plan.NameEn,
                    row.GetInt32(7), row.GetInt32(8), row.GetInt32(9), row.GetInt64(10), row.GetString(11), JsonSerializer.Deserialize<Quote>(row.GetString(12))!,
                    row.Time(13), row.TimeOrNull(14), row.Id(15),
                    status == "AwaitingPayment" && paymentStatus != "Review" && DateTime.UtcNow - row.Time(13) < OrderLifetime,
                    status == "Paid" && !row.IsDBNull(16));
            },
            cancellationToken, ("account", accountId), ("order", orderId));
    }

    /// <summary>آخر مرجع دفع غير محسوم لطلب العميل، ليُسأل المزود عنه عند عودته من صفحة الدفع.</summary>
    public async Task<string?> OpenReferenceAsync(Guid accountId, Guid orderId, CancellationToken cancellationToken)
    {
        await using var connection = await platform.OpenAsync(cancellationToken);
        return await PortalSql.ScalarAsync<string>(connection, null,
            """
            SELECT TOP (1) payment.Reference FROM dbo.SubscriptionPayments AS payment
            JOIN dbo.SubscriptionOrders AS item ON item.OrderID = payment.OrderID
            WHERE item.OrderID = @order AND item.AccountID = @account AND item.Status = N'AwaitingPayment' AND payment.CheckoutUrl IS NOT NULL
              AND payment.Status IN (N'Pending', N'Failed') AND (payment.CheckedAt IS NULL OR payment.CheckedAt < DATEADD(SECOND, -3, SYSUTCDATETIME()))
            ORDER BY payment.CreatedAt DESC;
            """,
            cancellationToken, ("order", orderId), ("account", accountId));
    }

    private sealed record Lead(Guid LeadId, Guid Salesperson);

    private static async Task<Lead?> LeadAsync(SqlConnection connection, SqlTransaction transaction, string? link, CancellationToken cancellationToken) =>
        string.IsNullOrWhiteSpace(link) || link.Length > 100 ? null : await PortalSql.FirstAsync(connection, transaction,
            """
            SELECT lead.LeadID, lead.SalespersonID FROM dbo.SalesLeads AS lead JOIN dbo.VendorUsers AS seller ON seller.VendorUserID = lead.SalespersonID
            WHERE lead.LinkHash = @hash AND lead.LinkExpiresAt > SYSUTCDATETIME() AND seller.IsActive = 1;
            """,
            row => new Lead(row.GetGuid(0), row.GetGuid(1)), cancellationToken, ("hash", PortalTokens.Hash(link.Trim())));

    private async Task<(Subject Subject, Quote Quote)> PriceAsync(SqlConnection connection, SqlTransaction? transaction, Guid accountId, OrderInput input, CancellationToken cancellationToken)
    {
        var now = DateTime.UtcNow;
        var today = DateOnly.FromDateTime(now);
        if (input.OrderType is not (PricingRules.New or PricingRules.Renewal or PricingRules.Upgrade)) throw new PortalException("NOT_FOUND");
        if (input.OrderType == PricingRules.New)
        {
            var plan = await SellableAsync(connection, transaction, input.PlanId, cancellationToken);
            var company = (input.CompanyName ?? "").Trim();
            // الاسم مطلوب عند الشراء فقط؛ حساب السعر يعمل قبله.
            if (input.IdempotencyKey != Guid.Empty && company.Length is < 2 or > 200) throw new PortalException("COMPANY_NAME");
            var offer = PricingRules.BestOffer(await PortalCatalog.OffersAsync(connection, transaction, cancellationToken), input.OfferCode, plan.PlanId, input.OrderType, now);
            return (new Subject(plan, company, null), PricingRules.Full(plan, input.OrderType, input.Branches, input.Devices, input.WithSetup, offer));
        }

        var current = await PortalSql.FirstAsync(connection, transaction,
            $"""
            SELECT item.SubscriptionID, item.PlanID, license.CompanyName, license.Kind, license.ExpiresAt, license.SuspendedAt, license.MaxBranches, license.MaxDevices,
                   (SELECT COUNT(*) FROM dbo.CompanyBranches WHERE CompanyID = company.CompanyID),
                   (SELECT COUNT(*) FROM dbo.CompanyDevices WHERE CompanyID = company.CompanyID AND {LicenseSlots.CountedSql})
            FROM dbo.Subscriptions AS item
            JOIN dbo.Licenses AS license ON license.LicenseID = item.LicenseID
            LEFT JOIN dbo.Companies AS company ON company.LicenseID = license.LicenseID
            WHERE item.SubscriptionID = @id AND item.AccountID = @account;
            """,
            row => new
            {
                Id = row.GetGuid(0), Plan = row.Id(1), Company = row.GetString(2), Kind = row.GetString(3), Expires = row.Day(4), Suspended = !row.IsDBNull(5),
                Branches = row.GetInt32(6), Devices = row.GetInt32(7), UsedBranches = row.GetInt32(8), UsedDevices = row.GetInt32(9),
            },
            cancellationToken, ("id", input.SubscriptionId), ("account", accountId)) ?? throw new PortalException("NOT_FOUND", StatusCodes.Status404NotFound);
        if (current.Suspended) throw new PortalException("LICENSE_SUSPENDED", StatusCodes.Status409Conflict);
        if (current.Expires is not DateOnly expires) throw new PortalException("NO_EXPIRY", StatusCodes.Status409Conflict);
        if (input.Branches < current.UsedBranches || input.Devices < current.UsedDevices) throw new PortalException("BELOW_USED", StatusCodes.Status409Conflict);

        if (input.OrderType == PricingRules.Renewal)
        {
            var plan = await SellableAsync(connection, transaction, input.PlanId ?? current.Plan, cancellationToken, renewal: true);
            if (plan.Kind != current.Kind) throw new PortalException("PLAN_UNAVAILABLE");
            var offer = PricingRules.BestOffer(await PortalCatalog.OffersAsync(connection, transaction, cancellationToken), input.OfferCode, plan.PlanId, input.OrderType, now);
            return (new Subject(plan, current.Company, current.Id), PricingRules.Full(plan, input.OrderType, input.Branches, input.Devices, false, offer));
        }

        if (expires < today) throw new PortalException("LICENSE_EXPIRED", StatusCodes.Status409Conflict);
        var own = current.Plan is Guid id ? await PortalCatalog.PlanAsync(connection, transaction, id, cancellationToken) : null;
        if (own is null) throw new PortalException("PLAN_UNAVAILABLE");
        return (new Subject(own, current.Company, current.Id),
            PricingRules.ForUpgrade(own, current.Branches, current.Devices, input.Branches, input.Devices, expires.DayNumber - today.DayNumber + 1));
    }

    private async Task<Plan> SellableAsync(SqlConnection connection, SqlTransaction? transaction, Guid? planId, CancellationToken cancellationToken, bool renewal = false)
    {
        var plan = planId is Guid id ? await PortalCatalog.PlanAsync(connection, transaction, id, cancellationToken) : null;
        // المركزي الجديد يحتاج خادماً لقاعدته. التجديد لا ينشئ قاعدة.
        return plan is { IsActive: true } && (renewal || CanSell(plan)) ? plan : throw new PortalException("PLAN_UNAVAILABLE");
    }

    public bool CanSell(Plan plan) => plan.IsActive && (plan.Kind != PlatformRules.KindCentral || options.Value.CentralHosting.IsConfigured);
}
