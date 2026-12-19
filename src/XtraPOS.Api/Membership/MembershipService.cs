using System.Data;
using System.Security.Cryptography;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Options;
using XtraPOS.Api.Data;
using XtraPOS.Api.Setup;
using XtraPOS.Api.Sync;

namespace XtraPOS.Api.Membership;

public sealed class MembershipException(string code) : Exception(code)
{
    public string Code { get; } = code;
}

public sealed record MembershipVerificationCreated(Guid VerificationRequestId, string Token, DateTime ExpiresAtUtc, int PollingIntervalMs);
public sealed record MembershipVerificationView(Guid VerificationRequestId, string Status, DateTime ExpiresAtUtc, Guid CustomerId, Guid CounterId, Guid SaleContextId);
public sealed record MembershipPublicStatus(string Status, DateTime? ExpiresAtUtc, string? Code)
{
    /// <summary>اسم المحل الذي أنشأ الرمز، يظهر على موبايل الزبون (فارغ إن تعذّرت معرفته).</summary>
    public string? ShopName { get; init; }

    /// <summary>اسم الفرع، يظهر تحت اسم المحل حين يختلف عنه.</summary>
    public string? BranchName { get; init; }

    public MembershipPublicStatus WithShop(MembershipShop? shop) =>
        shop is null ? this : this with { ShopName = shop.ShopName, BranchName = shop.BranchName };
}
public sealed record MembershipSummary(bool Configured, int ActiveSessions, IReadOnlyList<string> Providers, DateTime? LastVerifiedAtUtc, string? Display)
{
    /// <summary>كل الحسابات الفعّالة المربوطة بالزبون (ملاحظة 3، 8 ديسمبر).</summary>
    public IReadOnlyList<MembershipAccountView> Accounts { get; init; } = [];
}

public sealed record MembershipAccountView(Guid IdentityId, string Provider, string Display, DateTime? LinkedAtUtc, DateTime? LastAuthenticatedAtUtc);

public sealed class MembershipService(
    SqlConnectionFactory connections,
    SyncEndpointStore endpoints,
    LocalAppHostState localHost,
    MembershipRelay relay,
    IOptions<MembershipOptions> options)
{
    public const string SessionCookie = "xtrapos-membership";
    public const string CsrfCookie = "xtrapos-membership-csrf";

    public MembershipOptions Options => options.Value;

    public bool RecordsBranchOperations => !string.IsNullOrWhiteSpace(localHost.BaseUrl);

    public async Task<MembershipVerificationCreated> CreateAsync(Guid businessId, Guid branchId, Guid counterId, Guid cashierUserId, Guid customerId, Guid saleContextId, CancellationToken cancellationToken)
    {
        if (!options.Value.Enabled) throw new MembershipException("MEMBERSHIP_SERVER_UNAVAILABLE");
        var connectionString = await CentralConnectionStringAsync(cancellationToken) ?? throw new MembershipException("MEMBERSHIP_SERVER_UNAVAILABLE");
        var token = MembershipTokens.CreateOpaqueToken();
        var id = Guid.NewGuid();
        var now = DateTime.UtcNow;
        var expires = now.AddSeconds(Math.Clamp(options.Value.QRExpirySeconds, 15, 300));
        await using var connection = new SqlConnection(connectionString);
        await connection.OpenAsync(cancellationToken);
        await using var transaction = (SqlTransaction)await connection.BeginTransactionAsync(cancellationToken);
        await using (var cancel = new SqlCommand(
            """
            UPDATE dbo.MembershipVerificationRequests
            SET Status = N'Cancelled', CancelledAt = SYSUTCDATETIME()
            WHERE BusinessID = @business AND BranchID = @branch AND CounterID = @counter
              AND Status = N'Pending' AND (SaleContextID = @sale OR CustomerID <> @customer);
            """, connection, transaction))
        {
            cancel.Parameters.AddWithValue("@business", businessId);
            cancel.Parameters.AddWithValue("@branch", branchId);
            cancel.Parameters.AddWithValue("@counter", counterId);
            cancel.Parameters.AddWithValue("@sale", saleContextId);
            cancel.Parameters.AddWithValue("@customer", customerId);
            await cancel.ExecuteNonQueryAsync(cancellationToken);
        }

        await using (var insert = new SqlCommand(
            """
            INSERT INTO dbo.MembershipVerificationRequests
                (VerificationRequestID, BusinessID, BranchID, CounterID, CustomerID, CashierUserID, SaleContextID, QRTokenHash, Status, CreatedAt, ExpiresAt, CorrelationID)
            VALUES
                (@id, @business, @branch, @counter, @customer, @cashier, @sale, @hash, N'Pending', SYSUTCDATETIME(), @expires, @correlation);
            """, connection, transaction))
        {
            insert.Parameters.AddWithValue("@id", id);
            insert.Parameters.AddWithValue("@business", businessId);
            insert.Parameters.AddWithValue("@branch", branchId);
            insert.Parameters.AddWithValue("@counter", counterId);
            insert.Parameters.AddWithValue("@customer", customerId == Guid.Empty ? DBNull.Value : customerId);
            insert.Parameters.AddWithValue("@cashier", cashierUserId);
            insert.Parameters.AddWithValue("@sale", saleContextId);
            insert.Parameters.Add("@hash", SqlDbType.Binary, 32).Value = MembershipTokens.Hash(token);
            insert.Parameters.AddWithValue("@expires", expires);
            insert.Parameters.AddWithValue("@correlation", Guid.NewGuid());
            await insert.ExecuteNonQueryAsync(cancellationToken);
        }

        await AuditAsync(connection, transaction, businessId, "VerificationRequested", customerId, id, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return new MembershipVerificationCreated(id, token, expires, options.Value.VerificationPollingIntervalMs);
    }

    public async Task<MembershipVerificationView?> ReadForPosAsync(Guid businessId, Guid branchId, Guid counterId, Guid verificationId, CancellationToken cancellationToken)
    {
        var connectionString = await CentralConnectionStringAsync(cancellationToken);
        if (connectionString is null) return null;
        await using var connection = new SqlConnection(connectionString);
        await connection.OpenAsync(cancellationToken);
        await using var command = new SqlCommand(
            """
            SELECT Status, ExpiresAt, CustomerID, CounterID, SaleContextID
            FROM dbo.MembershipVerificationRequests
            WHERE VerificationRequestID = @id AND BusinessID = @business AND BranchID = @branch AND CounterID = @counter;
            """, connection);
        command.Parameters.AddWithValue("@id", verificationId);
        command.Parameters.AddWithValue("@business", businessId);
        command.Parameters.AddWithValue("@branch", branchId);
        command.Parameters.AddWithValue("@counter", counterId);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken)) return null;
        var status = reader.GetString(0);
        var expires = DateTime.SpecifyKind(reader.GetDateTime(1), DateTimeKind.Utc);
        if (status == "Pending" && expires <= DateTime.UtcNow) status = "Expired";
        return new MembershipVerificationView(verificationId, status, expires, reader.IsDBNull(2) ? Guid.Empty : reader.GetGuid(2), reader.GetGuid(3), reader.GetGuid(4));
    }

    public async Task CancelAsync(Guid businessId, Guid branchId, Guid counterId, Guid verificationId, CancellationToken cancellationToken)
    {
        var connectionString = await CentralConnectionStringAsync(cancellationToken) ?? throw new MembershipException("MEMBERSHIP_SERVER_UNAVAILABLE");
        await using var connection = new SqlConnection(connectionString);
        await connection.OpenAsync(cancellationToken);
        await using var command = new SqlCommand(
            """
            UPDATE dbo.MembershipVerificationRequests
            SET Status = N'Cancelled', CancelledAt = SYSUTCDATETIME()
            WHERE VerificationRequestID = @id AND BusinessID = @business AND BranchID = @branch AND CounterID = @counter AND Status = N'Pending';
            """, connection);
        command.Parameters.AddWithValue("@id", verificationId);
        command.Parameters.AddWithValue("@business", businessId);
        command.Parameters.AddWithValue("@branch", branchId);
        command.Parameters.AddWithValue("@counter", counterId);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task CancelSaleAsync(Guid businessId, Guid branchId, Guid counterId, Guid saleContextId, CancellationToken cancellationToken)
    {
        var connectionString = await CentralConnectionStringAsync(cancellationToken);
        if (connectionString is null) return;
        await using var connection = new SqlConnection(connectionString);
        await connection.OpenAsync(cancellationToken);
        await using var command = new SqlCommand(
            """
            UPDATE dbo.MembershipVerificationRequests
            SET Status = N'Cancelled', CancelledAt = SYSUTCDATETIME()
            WHERE BusinessID = @business AND BranchID = @branch AND CounterID = @counter
              AND SaleContextID = @sale AND Status = N'Pending';
            """, connection);
        command.Parameters.AddWithValue("@business", businessId);
        command.Parameters.AddWithValue("@branch", branchId);
        command.Parameters.AddWithValue("@counter", counterId);
        command.Parameters.AddWithValue("@sale", saleContextId);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task<MembershipPublicStatus> PublicStatusAsync(string token, CancellationToken cancellationToken)
    {
        var connectionString = await CentralConnectionStringAsync(cancellationToken);
        if (connectionString is null) return new MembershipPublicStatus("Unavailable", null, "MEMBERSHIP_SERVER_UNAVAILABLE");
        await using var connection = new SqlConnection(connectionString);
        await connection.OpenAsync(cancellationToken);
        await using var command = new SqlCommand(
            """
            SELECT request.Status, request.ExpiresAt, business.BusinessName, business.BusinessDisplayName, branch.BranchName
            FROM dbo.MembershipVerificationRequests AS request
            LEFT JOIN dbo.Businesses AS business ON business.BusinessID = request.BusinessID
            LEFT JOIN dbo.Branches AS branch ON branch.BranchID = request.BranchID
            WHERE request.QRTokenHash = @hash;
            """, connection);
        command.Parameters.Add("@hash", SqlDbType.Binary, 32).Value = MembershipTokens.Hash(token);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken)) return new MembershipPublicStatus("Missing", null, "MEMBERSHIP_REQUEST_NOT_FOUND");
        var status = reader.GetString(0);
        var expires = DateTime.SpecifyKind(reader.GetDateTime(1), DateTimeKind.Utc);
        var shop = MembershipShop.From(NullableString(reader, 2), NullableString(reader, 3), NullableString(reader, 4));
        if (status == "Pending" && expires <= DateTime.UtcNow) return new MembershipPublicStatus("Expired", expires, "MEMBERSHIP_QR_EXPIRED").WithShop(shop);
        return new MembershipPublicStatus(status, expires, null).WithShop(shop);
    }

    public async Task CompleteAsync(string token, string? sessionToken, CancellationToken cancellationToken)
    {
        var connectionString = await CentralConnectionStringAsync(cancellationToken) ?? throw new MembershipException("MEMBERSHIP_SERVER_UNAVAILABLE");
        await using var connection = new SqlConnection(connectionString);
        await connection.OpenAsync(cancellationToken);
        await using var transaction = (SqlTransaction)await connection.BeginTransactionAsync(IsolationLevel.Serializable, cancellationToken);
        var request = await ReadRequestAsync(connection, transaction, token, cancellationToken) ?? throw new MembershipException("MEMBERSHIP_REQUEST_NOT_FOUND");
        var session = await ReadSessionAsync(connection, transaction, sessionToken, cancellationToken);
        var boundCustomer = request.CustomerId ?? session?.CustomerId;
        var active = session is not null && boundCustomer is Guid activeCustomer && await CustomerActiveAsync(connection, transaction, activeCustomer, cancellationToken);
        var facts = new MembershipVerificationFacts(
            options.Value.Enabled,
            session is not null,
            session?.Revoked ?? false,
            session is not null && (session.IdleExpiresAt <= DateTime.UtcNow || session.AbsoluteExpiresAt <= DateTime.UtcNow),
            session?.CustomerId,
            session?.BusinessId,
            boundCustomer ?? Guid.Empty,
            request.BusinessId,
            request.BranchId,
            request.CounterId,
            request.SaleContextId,
            request.BranchId,
            request.CounterId,
            request.SaleContextId,
            Enum.Parse<MembershipRequestStatus>(request.Status),
            request.ExpiresAt,
            DateTime.UtcNow,
            active || session is null,
            true);
        var code = MembershipRules.RejectionCode(facts);
        if (code is not null)
        {
            await AuditAsync(connection, transaction, request.BusinessId, "VerificationRejected", boundCustomer, request.Id, cancellationToken);
            await transaction.CommitAsync(cancellationToken);
            throw new MembershipException(code);
        }

        await using var update = new SqlCommand(
            """
            UPDATE dbo.MembershipVerificationRequests
            SET Status = N'Verified', VerifiedAt = SYSUTCDATETIME(), ConsumedAt = SYSUTCDATETIME(), VerifiedByMembershipSessionID = @session,
                CustomerID = COALESCE(CustomerID, @customer)
            WHERE VerificationRequestID = @id AND Status = N'Pending' AND ExpiresAt > SYSUTCDATETIME();
            """, connection, transaction);
        update.Parameters.AddWithValue("@session", session!.SessionId);
        update.Parameters.AddWithValue("@customer", (object?)boundCustomer ?? DBNull.Value);
        update.Parameters.AddWithValue("@id", request.Id);
        if (await update.ExecuteNonQueryAsync(cancellationToken) != 1)
        {
            await transaction.RollbackAsync(cancellationToken);
            throw new MembershipException("MEMBERSHIP_QR_ALREADY_USED");
        }

        await AuditAsync(connection, transaction, request.BusinessId, "VerificationSucceeded", boundCustomer, request.Id, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
    }

    /// <summary>
    /// هل للزبون بطاقة عضوية نشطة؟ null حين يتعذر الوصول إلى مكان العضوية.
    /// قرار المالك 19 ديسمبر 2026: أُلغيت عضوية حساب Google/Apple، فالعضوية هي البطاقة (Wallet) فقط.
    /// حسابات Google/Apple القديمة تبقى محفوظة ولا تُحسب، فصاحبها يُعامل كمن لا بطاقة له حتى يفعّل بطاقته.
    /// </summary>
    public async Task<bool?> HasActiveIdentityAsync(Guid customerId, CancellationToken cancellationToken)
    {
        try
        {
            await using var connection = await OpenCentralAsync(cancellationToken);
            await using var command = new SqlCommand(
                "SELECT CASE WHEN EXISTS (SELECT 1 FROM dbo.CustomerMembershipIdentities WHERE CustomerID = @customer AND Status = N'Active' AND Provider = N'Wallet') THEN 1 ELSE 0 END;",
                connection);
            command.Parameters.Add("@customer", SqlDbType.UniqueIdentifier).Value = customerId;
            return Convert.ToInt32(await command.ExecuteScalarAsync(cancellationToken)) == 1;
        }
        catch (Exception exception) when (exception is MembershipException or SqlException or InvalidOperationException)
        {
            return null;
        }
    }

    public async Task<MembershipSummary> SummaryAsync(Guid customerId, CancellationToken cancellationToken)
    {
        // من المكان نفسه الذي يُكتب فيه الربط (قاعدة الفرع على جهاز برنامج الفرع، وإلا المركز).
        SqlConnection connection;
        try
        {
            connection = await OpenCentralAsync(cancellationToken);
        }
        catch (Exception exception) when (exception is MembershipException or SqlException)
        {
            return new MembershipSummary(false, 0, [], null, null);
        }
        await using var connectionScope = connection;
        var providers = new List<string>();
        await using (var command = new SqlCommand(
            "SELECT Provider FROM dbo.CustomerMembershipIdentities WHERE CustomerID = @customer AND Status = N'Active';", connection))
        {
            command.Parameters.AddWithValue("@customer", customerId);
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken)) providers.Add(reader.GetString(0));
        }

        await using var sessions = new SqlCommand(
            """
            SELECT COUNT(*) FROM dbo.CustomerMembershipSessions
            WHERE CustomerID = @customer AND RevokedAt IS NULL AND IdleExpiresAt > SYSUTCDATETIME() AND AbsoluteExpiresAt > SYSUTCDATETIME();
            """, connection);
        sessions.Parameters.AddWithValue("@customer", customerId);
        var count = (int)(await sessions.ExecuteScalarAsync(cancellationToken) ?? 0);
        DateTime? lastVerified = null;
        await using (var last = new SqlCommand(
            """
            SELECT MAX(VerifiedAt) FROM dbo.MembershipVerificationRequests
            WHERE CustomerID = @customer AND Status = N'Verified';
            """, connection))
        {
            last.Parameters.AddWithValue("@customer", customerId);
            var value = await last.ExecuteScalarAsync(cancellationToken);
            if (value is DateTime verified) lastVerified = DateTime.SpecifyKind(verified, DateTimeKind.Utc);
        }
        string? display = null;
        await using (var shown = new SqlCommand(
            """
            SELECT TOP (1) ProviderAccountDisplay, ProviderEmail, ProviderSubject
            FROM dbo.CustomerMembershipIdentities
            WHERE CustomerID = @customer AND Status = N'Active'
            ORDER BY LinkedAt DESC;
            """, connection))
        {
            shown.Parameters.AddWithValue("@customer", customerId);
            await using var reader = await shown.ExecuteReaderAsync(cancellationToken);
            if (await reader.ReadAsync(cancellationToken))
            {
                var account = reader.IsDBNull(0) ? null : reader.GetString(0);
                var email = reader.IsDBNull(1) ? null : reader.GetString(1);
                var subject = reader.IsDBNull(2) ? null : reader.GetString(2);
                display = MembershipEnrollmentRules.VisibleIdentity(email, account, subject);
            }
        }
        var accounts = new List<MembershipAccountView>();
        await using (var list = new SqlCommand(
            """
            SELECT IdentityID, Provider, ProviderAccountDisplay, ProviderEmail, ProviderSubject, LinkedAt, LastAuthenticatedAt
            FROM dbo.CustomerMembershipIdentities
            WHERE CustomerID = @customer AND Status = N'Active'
            ORDER BY LinkedAt DESC;
            """, connection))
        {
            list.Parameters.AddWithValue("@customer", customerId);
            await using var reader = await list.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                var shownAs = MembershipEnrollmentRules.VisibleIdentity(
                    reader.IsDBNull(3) ? null : reader.GetString(3),
                    reader.IsDBNull(2) ? null : reader.GetString(2),
                    reader.IsDBNull(4) ? null : reader.GetString(4));
                accounts.Add(new MembershipAccountView(
                    reader.GetGuid(0),
                    reader.GetString(1),
                    shownAs ?? "",
                    reader.IsDBNull(5) ? null : DateTime.SpecifyKind(reader.GetDateTime(5), DateTimeKind.Utc),
                    reader.IsDBNull(6) ? null : DateTime.SpecifyKind(reader.GetDateTime(6), DateTimeKind.Utc)));
            }
        }
        return new MembershipSummary(options.Value.GoogleLoginEnabled || options.Value.AppleLoginEnabled, count, providers, lastVerified, display) { Accounts = accounts };
    }

    /// <summary>إلغاء ربط حساب واحد وجلساته، وتبقى حسابات الزبون الأخرى.</summary>
    public async Task<bool> UnlinkAccountAsync(Guid customerId, Guid identityId, CancellationToken cancellationToken)
    {
        await using var connection = await OpenCentralAsync(cancellationToken);
        await using var transaction = (SqlTransaction)await connection.BeginTransactionAsync(cancellationToken);
        await using (var identity = new SqlCommand(
            """
            UPDATE dbo.CustomerMembershipIdentities
            SET Status = N'Revoked', RevokedAt = SYSUTCDATETIME(), UpdatedAt = SYSUTCDATETIME()
            WHERE IdentityID = @identity AND CustomerID = @customer AND Status = N'Active';
            """, connection, transaction))
        {
            identity.Parameters.AddWithValue("@identity", identityId);
            identity.Parameters.AddWithValue("@customer", customerId);
            if (await identity.ExecuteNonQueryAsync(cancellationToken) != 1)
            {
                await transaction.RollbackAsync(cancellationToken);
                return false;
            }
        }
        await using (var sessions = new SqlCommand(
            """
            UPDATE dbo.CustomerMembershipSessions
            SET RevokedAt = SYSUTCDATETIME(), RevocationReason = N'StaffUnlink'
            WHERE IdentityID = @identity AND RevokedAt IS NULL;
            """, connection, transaction))
        {
            sessions.Parameters.AddWithValue("@identity", identityId);
            await sessions.ExecuteNonQueryAsync(cancellationToken);
        }
        if (RecordsBranchOperations)
        {
            await Sync.MembershipReplica.EnqueueAsync(connection, transaction, Sync.MembershipReplica.IdentityOperation, identityId, Guid.Empty, "إلغاء ربط حساب عضوية", cancellationToken);
        }
        await transaction.CommitAsync(cancellationToken);
        return true;
    }

    public async Task<(string Token, DateOnly Day)> EnsureCounterTokenAsync(Guid businessId, Guid branchId, Guid counterId, CancellationToken cancellationToken)
    {
        var today = MembershipCalendar.Today();
        await using var connection = await OpenCentralAsync(cancellationToken);
        await using var transaction = (SqlTransaction)await connection.BeginTransactionAsync(cancellationToken);
        var existing = await ReadCounterAsync(connection, transaction, counterId, cancellationToken);
        if (existing is null)
        {
            var created = MembershipTokens.CreateOpaqueToken();
            await using var insert = new SqlCommand(
                """
                INSERT INTO dbo.MembershipCounterCodes
                    (CounterID, BusinessID, BranchID, PublicToken, Status, UpdatedAt, TokenDay)
                VALUES
                    (@id, @business, @branch, @token, N'Waiting', SYSUTCDATETIME(), @day);
                """, connection, transaction);
            insert.Parameters.AddWithValue("@id", counterId);
            insert.Parameters.AddWithValue("@business", businessId);
            insert.Parameters.AddWithValue("@branch", branchId);
            insert.Parameters.AddWithValue("@token", created);
            insert.Parameters.Add("@day", SqlDbType.Date).Value = today.ToDateTime(TimeOnly.MinValue);
            try
            {
                await insert.ExecuteNonQueryAsync(cancellationToken);
                await transaction.CommitAsync(cancellationToken);
                return (created, today);
            }
            catch (SqlException)
            {
                await transaction.RollbackAsync(cancellationToken);
                var raced = await ReadCounterAsync(connection, null, counterId, cancellationToken);
                return (raced?.Token ?? created, raced?.Day ?? today);
            }
        }

        if (existing.Day == today)
        {
            await transaction.CommitAsync(cancellationToken);
            return (existing.Token, today);
        }

        if (existing.Day is null)
        {
            await using var stamp = new SqlCommand(
                "UPDATE dbo.MembershipCounterCodes SET TokenDay = @day WHERE CounterID = @id AND TokenDay IS NULL;",
                connection, transaction);
            stamp.Parameters.Add("@day", SqlDbType.Date).Value = today.ToDateTime(TimeOnly.MinValue);
            stamp.Parameters.AddWithValue("@id", counterId);
            await stamp.ExecuteNonQueryAsync(cancellationToken);
            await transaction.CommitAsync(cancellationToken);
            return (existing.Token, today);
        }

        var token = MembershipTokens.CreateOpaqueToken();
        await using var rotate = new SqlCommand(
            """
            UPDATE dbo.MembershipCounterCodes
            SET PublicToken = @token, TokenDay = @day, Status = N'Waiting', RecognizedCustomerID = NULL, UpdatedAt = SYSUTCDATETIME()
            WHERE CounterID = @id;
            """, connection, transaction);
        rotate.Parameters.AddWithValue("@token", token);
        rotate.Parameters.Add("@day", SqlDbType.Date).Value = today.ToDateTime(TimeOnly.MinValue);
        rotate.Parameters.AddWithValue("@id", counterId);
        await rotate.ExecuteNonQueryAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return (token, today);
    }

    public async Task WatchCounterAsync(Guid counterId, Guid saleContextId, Guid? customerId, CancellationToken cancellationToken)
    {
        await using var connection = await OpenCentralAsync(cancellationToken);
        await using var command = new SqlCommand(
            """
            UPDATE dbo.MembershipCounterCodes
            SET SaleContextID = @sale, CustomerID = @customer, UpdatedAt = SYSUTCDATETIME()
            WHERE CounterID = @id;
            """, connection);
        command.Parameters.AddWithValue("@sale", saleContextId);
        command.Parameters.AddWithValue("@customer", (object?)customerId ?? DBNull.Value);
        command.Parameters.AddWithValue("@id", counterId);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task<(string Status, Guid? CustomerId, string? Account, string? Provider)> ConsumeCounterResultAsync(Guid counterId, CancellationToken cancellationToken)
    {
        await using var connection = await OpenCentralAsync(cancellationToken);
        await using var command = new SqlCommand(
            """
            UPDATE dbo.MembershipCounterCodes
            SET Status = N'Waiting', RecognizedCustomerID = NULL
            OUTPUT deleted.Status, deleted.RecognizedCustomerID, deleted.PendingEmail, deleted.PendingSubject, deleted.PendingProvider
            WHERE CounterID = @id AND Status IN (N'Verified', N'Unlinked', N'Rejected');
            """, connection);
        command.Parameters.AddWithValue("@id", counterId);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken)) return ("Waiting", null, null, null);
        var status = reader.GetString(0);
        var customer = reader.IsDBNull(1) ? (Guid?)null : reader.GetGuid(1);
        string? account = null;
        string? provider = null;
        if (status == "Unlinked")
        {
            account = MembershipCounterRules.AccountDisplay(
                reader.IsDBNull(2) ? null : reader.GetString(2),
                reader.IsDBNull(3) ? null : reader.GetString(3));
            provider = reader.IsDBNull(4) ? null : reader.GetString(4);
        }
        return (status, customer, account, provider);
    }

    public async Task<MembershipPublicStatus> CounterStatusAsync(string token, CancellationToken cancellationToken)
    {
        var relayed = RelayCounterStatus(token);
        MembershipPublicStatus? stored = null;
        try
        {
            stored = await ReadStoredCounterStatusAsync(token, cancellationToken);
        }
        catch (Exception exception) when (exception is MembershipException or SqlException)
        {
            stored = null;
        }

        var shop = stored?.ShopName is string storedShop ? new MembershipShop(storedShop, stored.BranchName) : relay.ReadCounterShop(token);
        if (relayed is not null && (stored is null || stored.Status is "Missing")) return relayed.WithShop(shop);
        return (stored ?? relayed ?? new MembershipPublicStatus("Missing", null, "MEMBERSHIP_SERVER_UNAVAILABLE")).WithShop(shop);
    }

    /// <summary>اسم المحل والفرع لرمز نقطة البيع، ليُنشر مع الرمز على الخادم العام. لا يرمي أبداً.</summary>
    public async Task<MembershipShop?> ReadCounterShopAsync(string token, CancellationToken cancellationToken)
    {
        try
        {
            await using var connection = await OpenCentralAsync(cancellationToken);
            await using var command = new SqlCommand(
                """
                SELECT business.BusinessName, business.BusinessDisplayName, branch.BranchName
                FROM dbo.MembershipCounterCodes AS code
                LEFT JOIN dbo.Businesses AS business ON business.BusinessID = code.BusinessID
                LEFT JOIN dbo.Branches AS branch ON branch.BranchID = code.BranchID
                WHERE code.PublicToken = @token;
                """, connection);
            command.Parameters.AddWithValue("@token", token);
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            if (!await reader.ReadAsync(cancellationToken)) return null;
            return MembershipShop.From(NullableString(reader, 0), NullableString(reader, 1), NullableString(reader, 2));
        }
        catch (Exception exception) when (exception is MembershipException or SqlException or InvalidOperationException)
        {
            return null;
        }
    }

    private static string? NullableString(SqlDataReader reader, int ordinal) => reader.IsDBNull(ordinal) ? null : reader.GetString(ordinal);

    public bool CounterRelayRecognized(string token) =>
        relay.ReadCounter(token, DateTime.UtcNow)?.Status == "Verified";

    /// <summary>الحساب الذي وصل لتوّه عبر الوسيط لرمز النقطة، ليُحفظ على موبايل الزبون.</summary>
    public MembershipRememberedIdentity? CounterRelayIdentity(string token) =>
        MembershipRememberCookie.From(relay.ReadCounter(token, DateTime.UtcNow));

    public async Task<string?> ReadCounterTokenAsync(Guid counterId, CancellationToken cancellationToken)
    {
        await using var connection = await OpenCentralAsync(cancellationToken);
        await using var command = new SqlCommand(
            "SELECT PublicToken FROM dbo.MembershipCounterCodes WHERE CounterID = @id;", connection);
        command.Parameters.AddWithValue("@id", counterId);
        var value = await command.ExecuteScalarAsync(cancellationToken);
        return value as string;
    }

    public async Task ApplyRemoteCounterAsync(string token, SharedCounterView view, CancellationToken cancellationToken)
    {
        if (view.Status != "Verified" || string.IsNullOrWhiteSpace(view.Subject)) return;
        await using var connection = await OpenCentralAsync(cancellationToken);
        Guid? customer = null;
        await using (var lookup = new SqlCommand(
            """
            SELECT TOP (1) CustomerID
            FROM dbo.CustomerMembershipIdentities
            WHERE Provider = @provider AND ProviderSubject = @subject AND Status = N'Active';
            """,
            connection))
        {
            lookup.Parameters.AddWithValue("@provider", string.IsNullOrWhiteSpace(view.Provider) ? "Google" : view.Provider);
            lookup.Parameters.AddWithValue("@subject", view.Subject);
            var value = await lookup.ExecuteScalarAsync(cancellationToken);
            if (value is Guid id) customer = id;
        }

        // حساب غير مسجّل (م3): يُحفظ دقائق ليضيف البائع الزبون أو يربطه بزبون موجود.
        await using var update = new SqlCommand(
            """
            UPDATE dbo.MembershipCounterCodes
            SET Status = @status, RecognizedCustomerID = @customer, UpdatedAt = SYSUTCDATETIME(),
                PendingProvider = CASE WHEN @customer IS NULL THEN @provider END,
                PendingSubject = CASE WHEN @customer IS NULL THEN @subject END,
                PendingEmail = CASE WHEN @customer IS NULL THEN @email END,
                PendingAt = CASE WHEN @customer IS NULL THEN SYSUTCDATETIME() END
            WHERE PublicToken = @token AND Status = N'Waiting';
            """,
            connection);
        update.Parameters.AddWithValue("@status", customer is null ? "Unlinked" : "Verified");
        update.Parameters.Add("@customer", SqlDbType.UniqueIdentifier).Value = (object?)customer ?? DBNull.Value;
        update.Parameters.AddWithValue("@provider", string.IsNullOrWhiteSpace(view.Provider) ? "Google" : view.Provider);
        update.Parameters.AddWithValue("@subject", view.Subject);
        update.Parameters.AddWithValue("@email", string.IsNullOrWhiteSpace(view.Email) ? DBNull.Value : (object)view.Email);
        update.Parameters.AddWithValue("@token", token);
        await update.ExecuteNonQueryAsync(cancellationToken);
    }

    /// <summary>المسار المباشر (بلا وسيط): حساب غير مسجّل بعد الدخول على هذا الخادم نفسه.</summary>
    public async Task MarkCounterUnlinkedAsync(string token, Guid attemptId, CancellationToken cancellationToken)
    {
        await using var connection = await OpenCentralAsync(cancellationToken);
        await using var command = new SqlCommand(
            """
            UPDATE code
            SET Status = N'Unlinked', RecognizedCustomerID = NULL,
                PendingProvider = attempt.Provider, PendingSubject = attempt.ProviderSubject, PendingEmail = NULL, PendingAt = SYSUTCDATETIME()
            FROM dbo.MembershipCounterCodes AS code
            CROSS JOIN dbo.MembershipAuthAttempts AS attempt
            WHERE code.PublicToken = @token AND code.UpdatedAt > DATEADD(minute, -2, SYSUTCDATETIME())
              AND attempt.AttemptID = @attempt AND attempt.ProviderSubject IS NOT NULL;
            """, connection);
        command.Parameters.AddWithValue("@token", token);
        command.Parameters.AddWithValue("@attempt", attemptId);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    private MembershipPublicStatus? RelayCounterStatus(string token)
    {
        var relayed = relay.ReadCounter(token, DateTime.UtcNow);
        if (relayed is null) return null;
        if (relayed.Status == "Expired") return new MembershipPublicStatus("Expired", null, "MEMBERSHIP_COUNTER_IDLE");
        return new MembershipPublicStatus("Pending", DateTime.UtcNow, null);
    }

    private async Task<MembershipPublicStatus> ReadStoredCounterStatusAsync(string token, CancellationToken cancellationToken)
    {
        await using var connection = await OpenCentralAsync(cancellationToken);
        await using var command = new SqlCommand(
            """
            SELECT code.UpdatedAt, business.BusinessName, business.BusinessDisplayName, branch.BranchName
            FROM dbo.MembershipCounterCodes AS code
            LEFT JOIN dbo.Businesses AS business ON business.BusinessID = code.BusinessID
            LEFT JOIN dbo.Branches AS branch ON branch.BranchID = code.BranchID
            WHERE code.PublicToken = @token;
            """, connection);
        command.Parameters.AddWithValue("@token", token);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken)) return new MembershipPublicStatus("Missing", null, "MEMBERSHIP_REQUEST_NOT_FOUND");
        var updated = DateTime.SpecifyKind(reader.GetDateTime(0), DateTimeKind.Utc);
        var shop = MembershipShop.From(NullableString(reader, 1), NullableString(reader, 2), NullableString(reader, 3));
        if (updated <= DateTime.UtcNow.AddMinutes(-2)) return new MembershipPublicStatus("Expired", updated, "MEMBERSHIP_COUNTER_IDLE").WithShop(shop);
        return new MembershipPublicStatus("Pending", updated, null).WithShop(shop);
    }

    public async Task MarkCounterAsync(string token, string status, Guid? customerId, CancellationToken cancellationToken)
    {
        await using var connection = await OpenCentralAsync(cancellationToken);
        await using var command = new SqlCommand(
            """
            UPDATE dbo.MembershipCounterCodes
            SET Status = @status, RecognizedCustomerID = @customer
            WHERE PublicToken = @token AND UpdatedAt > DATEADD(minute, -2, SYSUTCDATETIME());
            """, connection);
        command.Parameters.AddWithValue("@status", status);
        command.Parameters.AddWithValue("@customer", (object?)customerId ?? DBNull.Value);
        command.Parameters.AddWithValue("@token", token);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    public Task<string> CompleteCounterAsync(string token, string? sessionToken, CancellationToken cancellationToken) =>
        CompleteCounterAsync(token, sessionToken, null, cancellationToken);

    public async Task<string> CompleteCounterAsync(string token, string? sessionToken, MembershipRememberedIdentity? remembered, CancellationToken cancellationToken)
    {
        var relayed = relay.ReadCounter(token, DateTime.UtcNow);
        if (relayed is not null)
        {
            if (relayed.Status == "Verified") return "Sent";
            if (relayed.Status == "Expired") throw new MembershipException("MEMBERSHIP_QR_EXPIRED");
            // 15 ديسمبر 2026: موبايل يتذكر حسابه → الحساب يصل لشاشة البيع فوراً بلا Google.
            if (remembered is not null && relay.CompleteCounterRemembered(token, remembered.Provider, remembered.Subject, remembered.Email, remembered.Display, DateTime.UtcNow))
            {
                return "Sent";
            }
            throw new MembershipException("MEMBERSHIP_SESSION_REQUIRED");
        }

        await using var connection = await OpenCentralAsync(cancellationToken);
        await using var transaction = (SqlTransaction)await connection.BeginTransactionAsync(cancellationToken);
        DateTime updated;
        await using (var read = new SqlCommand("SELECT UpdatedAt FROM dbo.MembershipCounterCodes WHERE PublicToken = @token;", connection, transaction))
        {
            read.Parameters.AddWithValue("@token", token);
            var value = await read.ExecuteScalarAsync(cancellationToken);
            if (value is not DateTime seen) throw new MembershipException("MEMBERSHIP_REQUEST_NOT_FOUND");
            updated = DateTime.SpecifyKind(seen, DateTimeKind.Utc);
        }
        if (updated <= DateTime.UtcNow.AddMinutes(-2)) throw new MembershipException("MEMBERSHIP_QR_EXPIRED");
        var session = await ReadSessionAsync(connection, transaction, sessionToken, cancellationToken);
        if (session is null) throw new MembershipException("MEMBERSHIP_SESSION_REQUIRED");
        if (session.Revoked) throw new MembershipException("MEMBERSHIP_SESSION_REVOKED");
        if (session.IdleExpiresAt <= DateTime.UtcNow || session.AbsoluteExpiresAt <= DateTime.UtcNow) throw new MembershipException("MEMBERSHIP_SESSION_EXPIRED");
        await using var command = new SqlCommand(
            """
            UPDATE dbo.MembershipCounterCodes
            SET Status = N'Verified', RecognizedCustomerID = @customer
            WHERE PublicToken = @token AND UpdatedAt > DATEADD(minute, -2, SYSUTCDATETIME());
            """, connection, transaction);
        command.Parameters.AddWithValue("@customer", session.CustomerId);
        command.Parameters.AddWithValue("@token", token);
        if (await command.ExecuteNonQueryAsync(cancellationToken) != 1) throw new MembershipException("MEMBERSHIP_QR_EXPIRED");
        await transaction.CommitAsync(cancellationToken);
        return "Verified";
    }

    private static async Task<CounterTokenRow?> ReadCounterAsync(SqlConnection connection, SqlTransaction? transaction, Guid counterId, CancellationToken cancellationToken)
    {
        await using var command = new SqlCommand(
            "SELECT PublicToken, TokenDay FROM dbo.MembershipCounterCodes WITH (UPDLOCK, HOLDLOCK) WHERE CounterID = @id;",
            connection, transaction);
        command.Parameters.AddWithValue("@id", counterId);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken)) return null;
        var token = reader.GetString(0);
        DateOnly? day = reader.IsDBNull(1) ? null : DateOnly.FromDateTime(reader.GetDateTime(1));
        return new CounterTokenRow(token, day);
    }

    private sealed record CounterTokenRow(string Token, DateOnly? Day);

    public async Task<(string Token, DateTime ExpiresAtUtc)> CreateEnrollmentQrAsync(Guid businessId, Guid cashierUserId, Guid? customerId, CancellationToken cancellationToken)
    {
        if (!options.Value.Enabled) throw new MembershipException("MEMBERSHIP_SERVER_UNAVAILABLE");
        var token = MembershipTokens.CreateOpaqueToken();
        var expires = DateTime.UtcNow.AddSeconds(Math.Clamp(options.Value.QRExpirySeconds, 15, 300));
        await using var connection = await OpenCentralAsync(cancellationToken);
        await using var command = new SqlCommand(
            """
            INSERT INTO dbo.MembershipEnrollmentRequests
                (EnrollmentID, BusinessID, CustomerID, TokenHash, Status, ExpiresAt, CreatedAt, CashierUserID)
            VALUES
                (NEWID(), @business, @customer, @hash, N'Pending', @expires, SYSUTCDATETIME(), @cashier);
            """, connection);
        command.Parameters.AddWithValue("@business", businessId);
        command.Parameters.AddWithValue("@customer", (object?)customerId ?? DBNull.Value);
        command.Parameters.Add("@hash", SqlDbType.Binary, 32).Value = MembershipTokens.Hash(token);
        command.Parameters.AddWithValue("@expires", expires);
        command.Parameters.AddWithValue("@cashier", cashierUserId);
        await command.ExecuteNonQueryAsync(cancellationToken);
        return (token, expires);
    }

    public async Task<(Guid EnrollmentId, string Token, DateTime ExpiresAtUtc)> CreateBranchEnrollmentQrAsync(Guid businessId, Guid cashierUserId, Guid? customerId, CancellationToken cancellationToken)
    {
        if (!options.Value.Enabled) throw new MembershipException("MEMBERSHIP_SERVER_UNAVAILABLE");
        var token = MembershipTokens.CreateOpaqueToken();
        var expires = DateTime.UtcNow.AddSeconds(Math.Clamp(options.Value.QRExpirySeconds, 15, 300));
        var enrollmentId = Guid.NewGuid();
        await using var connection = new SqlConnection(connections.CreateBranchConnectionString());
        await connection.OpenAsync(cancellationToken);
        await using var transaction = (SqlTransaction)await connection.BeginTransactionAsync(cancellationToken);
        await using (var command = new SqlCommand(
            """
            INSERT INTO dbo.MembershipEnrollmentRequests
                (EnrollmentID, BusinessID, CustomerID, TokenHash, Status, ExpiresAt, CreatedAt, CashierUserID)
            VALUES
                (@id, @business, @customer, @hash, N'Pending', @expires, SYSUTCDATETIME(), @cashier);
            """,
            connection,
            transaction))
        {
            command.Parameters.Add("@id", SqlDbType.UniqueIdentifier).Value = enrollmentId;
            command.Parameters.Add("@business", SqlDbType.UniqueIdentifier).Value = businessId;
            command.Parameters.Add("@customer", SqlDbType.UniqueIdentifier).Value = (object?)customerId ?? DBNull.Value;
            command.Parameters.Add("@hash", SqlDbType.Binary, 32).Value = MembershipTokens.Hash(token);
            command.Parameters.Add("@expires", SqlDbType.DateTime2).Value = expires;
            command.Parameters.Add("@cashier", SqlDbType.UniqueIdentifier).Value = cashierUserId;
            await command.ExecuteNonQueryAsync(cancellationToken);
        }

        await Sync.MembershipReplica.EnqueueAsync(
            connection,
            transaction,
            Sync.MembershipReplica.EnrollmentOperation,
            enrollmentId,
            cashierUserId,
            "تسجيل عضوية",
            cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return (enrollmentId, token, expires);
    }

    public Task SaveSharedEnrollmentAsync(SharedEnrollmentPublish publish, CancellationToken cancellationToken)
    {
        if (publish.EnrollmentId == Guid.Empty || publish.BusinessId == Guid.Empty || publish.CashierUserId == Guid.Empty) throw new MembershipException("MEMBERSHIP_REQUEST_NOT_FOUND");
        if (!MembershipLinks.IsEnrollmentToken(publish.Token)) throw new MembershipException("MEMBERSHIP_REQUEST_NOT_FOUND");
        var expires = DateTime.SpecifyKind(publish.ExpiresAtUtc, DateTimeKind.Utc);
        if (cancellationToken.IsCancellationRequested) return Task.FromCanceled(cancellationToken);
        if (expires <= DateTime.UtcNow || expires > DateTime.UtcNow.AddMinutes(15)) throw new MembershipException("MEMBERSHIP_QR_EXPIRED");
        relay.Publish(publish, DateTime.UtcNow);
        return Task.CompletedTask;
    }

    public async Task<SharedEnrollmentView?> ReadSharedEnrollmentAsync(string token, CancellationToken cancellationToken)
    {
        if (!MembershipLinks.IsEnrollmentToken(token)) return null;
        var relayed = relay.Read(token, DateTime.UtcNow);
        if (relayed is not null) return relayed;
        try
        {
            return await ReadSharedEnrollmentFromSqlAsync(token, cancellationToken);
        }
        catch (Exception exception) when (exception is MembershipException or SqlException)
        {
            return null;
        }
    }

    private async Task<SharedEnrollmentView?> ReadSharedEnrollmentFromSqlAsync(string token, CancellationToken cancellationToken)
    {
        await using var connection = await OpenCentralAsync(cancellationToken);
        string status;
        DateTime expires;
        string? provider;
        string? subject;
        string? display;
        string? email;
        await using (var command = new SqlCommand(
            """
            SELECT Status, ExpiresAt, Provider, ProviderSubject, ProviderAccountDisplay, ProviderEmail
            FROM dbo.MembershipEnrollmentRequests
            WHERE TokenHash = @hash;
            """,
            connection))
        {
            command.Parameters.Add("@hash", SqlDbType.Binary, 32).Value = MembershipTokens.Hash(token);
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            if (!await reader.ReadAsync(cancellationToken)) return null;
            status = reader.GetString(0);
            expires = DateTime.SpecifyKind(reader.GetDateTime(1), DateTimeKind.Utc);
            provider = reader.IsDBNull(2) ? null : reader.GetString(2);
            subject = reader.IsDBNull(3) ? null : reader.GetString(3);
            display = reader.IsDBNull(4) ? null : reader.GetString(4);
            email = reader.IsDBNull(5) ? null : reader.GetString(5);
        }

        if (status == "Pending" && expires <= DateTime.UtcNow) status = "Expired";
        Guid? attemptId = null;
        DateTime? attemptExpires = null;
        if (!string.IsNullOrWhiteSpace(subject) && status is not "Expired")
        {
            await using var attempt = new SqlCommand(
                """
                SELECT TOP (1) AttemptID, ExpiresAt
                FROM dbo.MembershipAuthAttempts
                WHERE Provider = @provider AND ProviderSubject = @subject AND Status = N'Authenticated' AND ExpiresAt > SYSUTCDATETIME()
                ORDER BY CreatedAt DESC;
                """,
                connection);
            attempt.Parameters.AddWithValue("@provider", provider ?? "Google");
            attempt.Parameters.AddWithValue("@subject", subject);
            await using var reader = await attempt.ExecuteReaderAsync(cancellationToken);
            if (await reader.ReadAsync(cancellationToken))
            {
                attemptId = reader.GetGuid(0);
                attemptExpires = DateTime.SpecifyKind(reader.GetDateTime(1), DateTimeKind.Utc);
            }
        }

        return new SharedEnrollmentView(status, provider, display, subject, email, attemptId, attemptExpires);
    }

    public async Task ImportSharedEnrollmentAsync(string token, SharedEnrollmentView view, CancellationToken cancellationToken)
    {
        if (!MembershipLinks.IsEnrollmentToken(token) || view.AttemptId is null || string.IsNullOrWhiteSpace(view.Subject)) return;
        var expires = view.AttemptExpiresAtUtc is DateTime attemptExpires && attemptExpires > DateTime.UtcNow
            ? DateTime.SpecifyKind(attemptExpires, DateTimeKind.Utc)
            : DateTime.UtcNow.AddMinutes(15);
        await using var connection = new SqlConnection(connections.CreateBranchConnectionString());
        await connection.OpenAsync(cancellationToken);
        await using var transaction = (SqlTransaction)await connection.BeginTransactionAsync(cancellationToken);
        await using (var update = new SqlCommand(
            """
            UPDATE dbo.MembershipEnrollmentRequests
            SET Provider = @provider, ProviderSubject = @subject, ProviderEmail = @email, ProviderAccountDisplay = @display
            WHERE TokenHash = @hash AND Status = N'Pending';
            """,
            connection,
            transaction))
        {
            update.Parameters.AddWithValue("@provider", string.IsNullOrWhiteSpace(view.Provider) ? "Google" : view.Provider);
            update.Parameters.AddWithValue("@subject", view.Subject);
            update.Parameters.AddWithValue("@email", (object?)view.Email ?? DBNull.Value);
            update.Parameters.AddWithValue("@display", (object?)view.Display ?? view.Email ?? view.Subject);
            update.Parameters.Add("@hash", SqlDbType.Binary, 32).Value = MembershipTokens.Hash(token);
            if (await update.ExecuteNonQueryAsync(cancellationToken) != 1)
            {
                await transaction.RollbackAsync(cancellationToken);
                return;
            }
        }

        await using (var insert = new SqlCommand(
            """
            IF NOT EXISTS (SELECT 1 FROM dbo.MembershipAuthAttempts WHERE AttemptID = @id)
            INSERT INTO dbo.MembershipAuthAttempts
                (AttemptID, BusinessID, CustomerID, Provider, StateHash, Nonce, PkceVerifier, ProviderSubject, Status, ExpiresAt, CreatedAt, OwnershipVerifiedAt)
            VALUES
                (@id, NULL, NULL, @provider, @state, N'imported', N'imported', @subject, N'Authenticated', @expires, SYSUTCDATETIME(), NULL);
            """,
            connection,
            transaction))
        {
            insert.Parameters.Add("@id", SqlDbType.UniqueIdentifier).Value = view.AttemptId.Value;
            insert.Parameters.AddWithValue("@provider", string.IsNullOrWhiteSpace(view.Provider) ? "Google" : view.Provider);
            insert.Parameters.Add("@state", SqlDbType.Binary, 32).Value = RandomNumberGenerator.GetBytes(32);
            insert.Parameters.AddWithValue("@subject", view.Subject);
            insert.Parameters.Add("@expires", SqlDbType.DateTime2).Value = expires;
            await insert.ExecuteNonQueryAsync(cancellationToken);
        }

        await transaction.CommitAsync(cancellationToken);
    }

    public async Task<(string Status, string? Provider, string? Display, Guid? AttemptId)> ReadEnrollmentQrAsync(string token, CancellationToken cancellationToken)
    {
        try
        {
            await using var central = await OpenCentralAsync(cancellationToken);
            var found = await ReadEnrollmentOnAsync(central, token, cancellationToken);
            if (found.Status != "Missing")
            {
                return found;
            }
        }
        catch (Exception exception) when (exception is MembershipException or SqlException)
        {
        }

        await using var branch = new SqlConnection(connections.CreateBranchConnectionString());
        await branch.OpenAsync(cancellationToken);
        return await ReadEnrollmentOnAsync(branch, token, cancellationToken);
    }

    private async Task<(string Status, string? Provider, string? Display, Guid? AttemptId)> ReadEnrollmentOnAsync(SqlConnection connection, string token, CancellationToken cancellationToken)
    {
        string? provider = null;
        string? subject = null;
        string? display = null;
        string status = "Pending";
        DateTime expires = DateTime.UtcNow;
        await using (var command = new SqlCommand(
            """
            SELECT Status, ExpiresAt, Provider, ProviderSubject, ProviderAccountDisplay, ProviderEmail
            FROM dbo.MembershipEnrollmentRequests
            WHERE TokenHash = @hash;
            """, connection))
        {
            command.Parameters.Add("@hash", SqlDbType.Binary, 32).Value = MembershipTokens.Hash(token);
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            if (!await reader.ReadAsync(cancellationToken)) return ("Missing", null, null, null);
            status = reader.GetString(0);
            expires = DateTime.SpecifyKind(reader.GetDateTime(1), DateTimeKind.Utc);
            provider = reader.IsDBNull(2) ? null : reader.GetString(2);
            subject = reader.IsDBNull(3) ? null : reader.GetString(3);
            var account = reader.IsDBNull(4) ? null : reader.GetString(4);
            var email = reader.IsDBNull(5) ? null : reader.GetString(5);
            display = MembershipEnrollmentRules.VisibleIdentity(email, account, subject);
        }
        if (status == "Pending" && expires <= DateTime.UtcNow) status = "Expired";
        if (string.IsNullOrWhiteSpace(subject)) return (status, provider, display, null);
        Guid? attemptId = null;
        await using (var attempt = new SqlCommand(
            """
            SELECT TOP (1) AttemptID
            FROM dbo.MembershipAuthAttempts
            WHERE Provider = @provider AND ProviderSubject = @subject AND Status = N'Authenticated' AND ExpiresAt > SYSUTCDATETIME()
            ORDER BY CreatedAt DESC;
            """, connection))
        {
            attempt.Parameters.AddWithValue("@provider", provider ?? "Google");
            attempt.Parameters.AddWithValue("@subject", subject);
            var value = await attempt.ExecuteScalarAsync(cancellationToken);
            if (value is Guid id) attemptId = id;
        }
        return (attemptId is null ? status : "Ready", provider, display, attemptId);
    }

    public async Task UnlinkAsync(Guid customerId, CancellationToken cancellationToken)
    {
        await using var connection = await OpenCentralAsync(cancellationToken);
        await using var transaction = (SqlTransaction)await connection.BeginTransactionAsync(cancellationToken);
        var revoked = new List<Guid>();
        await using (var identities = new SqlCommand(
            """
            UPDATE dbo.CustomerMembershipIdentities
            SET Status = N'Revoked', RevokedAt = SYSUTCDATETIME(), UpdatedAt = SYSUTCDATETIME()
            OUTPUT inserted.IdentityID
            WHERE CustomerID = @customer AND Status = N'Active';
            """, connection, transaction))
        {
            identities.Parameters.Add("@customer", SqlDbType.UniqueIdentifier).Value = customerId;
            await using var reader = await identities.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                revoked.Add(reader.GetGuid(0));
            }
        }

        await using (var sessions = new SqlCommand(
            """
            UPDATE dbo.CustomerMembershipSessions
            SET RevokedAt = SYSUTCDATETIME(), RevocationReason = N'StaffUnlink'
            WHERE CustomerID = @customer AND RevokedAt IS NULL;
            """, connection, transaction))
        {
            sessions.Parameters.AddWithValue("@customer", customerId);
            await sessions.ExecuteNonQueryAsync(cancellationToken);
        }

        if (RecordsBranchOperations)
        {
            foreach (var identityId in revoked)
            {
                await Sync.MembershipReplica.EnqueueAsync(
                    connection,
                    transaction,
                    Sync.MembershipReplica.IdentityOperation,
                    identityId,
                    Guid.Empty,
                    "إلغاء ربط العضوية",
                    cancellationToken);
            }
        }

        await transaction.CommitAsync(cancellationToken);
    }

    public async Task RevokeAllAsync(Guid customerId, CancellationToken cancellationToken)
    {
        var connectionString = await CentralConnectionStringAsync(cancellationToken) ?? throw new MembershipException("MEMBERSHIP_SERVER_UNAVAILABLE");
        await using var connection = new SqlConnection(connectionString);
        await connection.OpenAsync(cancellationToken);
        await using var command = new SqlCommand(
            """
            UPDATE dbo.CustomerMembershipSessions
            SET RevokedAt = SYSUTCDATETIME(), RevocationReason = N'StaffRevokeAll'
            WHERE CustomerID = @customer AND RevokedAt IS NULL;
            """, connection);
        command.Parameters.AddWithValue("@customer", customerId);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    internal async Task<SqlConnection> OpenCentralAsync(CancellationToken cancellationToken)
    {
        if (!string.IsNullOrWhiteSpace(localHost.BaseUrl))
        {
            var branch = new SqlConnection(connections.CreateBranchConnectionString());
            await branch.OpenAsync(cancellationToken);
            return branch;
        }

        var own = connections.CreateBranchConnectionString();
        string? connectionString;
        try
        {
            connectionString = await CentralConnectionStringAsync(cancellationToken);
        }
        catch (SqlException) when (options.Value.Enabled)
        {
            connectionString = own;
        }

        if (connectionString is null) throw new MembershipException("MEMBERSHIP_SERVER_UNAVAILABLE");
        try
        {
            var connection = new SqlConnection(connectionString);
            await connection.OpenAsync(cancellationToken);
            return connection;
        }
        catch (SqlException) when (options.Value.Enabled && !string.Equals(connectionString, own, StringComparison.Ordinal))
        {
            var connection = new SqlConnection(own);
            await connection.OpenAsync(cancellationToken);
            return connection;
        }
    }

    internal async Task<string> CreateSessionAsync(SqlConnection connection, SqlTransaction transaction, Guid businessId, Guid customerId, Guid identityId, CancellationToken cancellationToken)
    {
        var secret = MembershipTokens.CreateOpaqueToken();
        var now = DateTime.UtcNow;
        await using var command = new SqlCommand(
            """
            INSERT INTO dbo.CustomerMembershipSessions
                (SessionID, BusinessID, CustomerID, IdentityID, SessionTokenHash, CreatedAt, LastUsedAt, IdleExpiresAt, AbsoluteExpiresAt, DeviceDisplayName, BrowserFamily, Platform, LastSeenAt)
            VALUES
                (NEWID(), @business, @customer, @identity, @hash, SYSUTCDATETIME(), SYSUTCDATETIME(), @idle, @absolute, NULL, NULL, NULL, SYSUTCDATETIME());
            """, connection, transaction);
        command.Parameters.AddWithValue("@business", businessId);
        command.Parameters.AddWithValue("@customer", customerId);
        command.Parameters.AddWithValue("@identity", identityId);
        command.Parameters.Add("@hash", SqlDbType.Binary, 32).Value = MembershipTokens.Hash(secret);
        command.Parameters.AddWithValue("@idle", now.AddDays(Math.Clamp(options.Value.SessionIdleDays, 1, 365)));
        command.Parameters.AddWithValue("@absolute", now.AddDays(Math.Clamp(options.Value.SessionAbsoluteDays, 1, 400)));
        await command.ExecuteNonQueryAsync(cancellationToken);
        await AuditAsync(connection, transaction, businessId, "SessionCreated", customerId, null, cancellationToken);
        return secret;
    }

    private async Task<string?> CentralConnectionStringAsync(CancellationToken cancellationToken)
    {
        await using var connection = new SqlConnection(connections.CreateBranchConnectionString());
        await connection.OpenAsync(cancellationToken);
        await using var roleCommand = new SqlCommand("SELECT SettingValue FROM dbo.SystemSettings WHERE SettingKey = N'DatabaseRole';", connection);
        var role = await roleCommand.ExecuteScalarAsync(cancellationToken) as string;
        if (string.Equals(role, DatabaseRole.Central, StringComparison.Ordinal))
        {
            return connections.CreateBranchConnectionString();
        }

        var endpoint = await endpoints.GetAsync(DatabaseRole.Central, cancellationToken);
        if (endpoint is null || !string.Equals(endpoint.Status, SqlEndpointSettings.Linked, StringComparison.Ordinal))
        {
            return options.Value.Enabled ? connections.CreateBranchConnectionString() : null;
        }

        var settings = await endpoints.ReadSettingsAsync(DatabaseRole.Central, cancellationToken);
        return settings?.BuildConnectionString(settings.DatabaseName) ?? (options.Value.Enabled ? connections.CreateBranchConnectionString() : null);
    }

    private static async Task<RequestRow?> ReadRequestAsync(SqlConnection connection, SqlTransaction transaction, string token, CancellationToken cancellationToken)
    {
        await using var command = new SqlCommand(
            """
            SELECT VerificationRequestID, BusinessID, BranchID, CounterID, CustomerID, SaleContextID, Status, ExpiresAt
            FROM dbo.MembershipVerificationRequests WHERE QRTokenHash = @hash;
            """, connection, transaction);
        command.Parameters.Add("@hash", SqlDbType.Binary, 32).Value = MembershipTokens.Hash(token);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken)) return null;
        return new RequestRow(reader.GetGuid(0), reader.GetGuid(1), reader.GetGuid(2), reader.GetGuid(3), reader.IsDBNull(4) ? null : reader.GetGuid(4), reader.GetGuid(5), reader.GetString(6), DateTime.SpecifyKind(reader.GetDateTime(7), DateTimeKind.Utc));
    }

    private static async Task<SessionRow?> ReadSessionAsync(SqlConnection connection, SqlTransaction transaction, string? sessionToken, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(sessionToken)) return null;
        await using var command = new SqlCommand(
            """
            SELECT SessionID, BusinessID, CustomerID, RevokedAt, IdleExpiresAt, AbsoluteExpiresAt
            FROM dbo.CustomerMembershipSessions WHERE SessionTokenHash = @hash;
            """, connection, transaction);
        command.Parameters.Add("@hash", SqlDbType.Binary, 32).Value = MembershipTokens.Hash(sessionToken);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken)) return null;
        return new SessionRow(reader.GetGuid(0), reader.GetGuid(1), reader.GetGuid(2), !reader.IsDBNull(3), DateTime.SpecifyKind(reader.GetDateTime(4), DateTimeKind.Utc), DateTime.SpecifyKind(reader.GetDateTime(5), DateTimeKind.Utc));
    }

    private static async Task<bool> CustomerActiveAsync(SqlConnection connection, SqlTransaction transaction, Guid customerId, CancellationToken cancellationToken)
    {
        await using var command = new SqlCommand("SELECT IsActive FROM dbo.Customers WHERE CustomerID = @id;", connection, transaction);
        command.Parameters.AddWithValue("@id", customerId);
        var value = await command.ExecuteScalarAsync(cancellationToken);
        return value is bool active && active;
    }

    private static async Task AuditAsync(SqlConnection connection, SqlTransaction transaction, Guid businessId, string code, Guid? customerId, Guid? requestId, CancellationToken cancellationToken)
    {
        await using var command = new SqlCommand(
            """
            INSERT INTO dbo.MembershipVerificationAudit (AuditID, BusinessID, EventCode, CustomerID, VerificationRequestID, CorrelationID, CreatedAt)
            VALUES (NEWID(), @business, @code, @customer, @request, NEWID(), SYSUTCDATETIME());
            """, connection, transaction);
        command.Parameters.AddWithValue("@business", businessId);
        command.Parameters.AddWithValue("@code", code);
        command.Parameters.AddWithValue("@customer", (object?)customerId ?? DBNull.Value);
        command.Parameters.AddWithValue("@request", (object?)requestId ?? DBNull.Value);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    private sealed record RequestRow(Guid Id, Guid BusinessId, Guid BranchId, Guid CounterId, Guid? CustomerId, Guid SaleContextId, string Status, DateTime ExpiresAt);
    private sealed record SessionRow(Guid SessionId, Guid BusinessId, Guid CustomerId, bool Revoked, DateTime IdleExpiresAt, DateTime AbsoluteExpiresAt);
}
