using System.Data;
using Microsoft.AspNetCore.Http;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Hosting;
using XtraPOS.Api.Catalog;
using XtraPOS.Api.Data;
using XtraPOS.Api.Diagnostics;
using XtraPOS.Api.Membership;
using XtraPOS.Api.Sync;

namespace XtraPOS.Api.Customers;

public sealed class CustomerMasterService(
    SqlConnectionFactory connections,
    SyncEndpointStore endpoints,
    CustomerPasskeyService passkeys,
    MembershipService membership,
    BranchCardOutboxSync cardSync,
    IHostEnvironment environment,
    ILogger<CustomerMasterService> logger)
{
    public const string CentralAuthority = "Central";
    public const string BranchAuthority = "Branch";

    public const string ReplicaAuthority = "BranchReplica";
    public const string SyncCurrent = "Current";
    public const string SyncOffline = "Offline";
    public const string SyncPreparing = "Preparing";
    public const string SyncFailed = "Failed";

    public async Task<CustomerPage> ListAsync(CustomerListFilter filter, CancellationToken cancellationToken)
    {
        var (connectionString, authority, syncState) = await CustomerReadTargetAsync(cancellationToken);
        try
        {
            var page = await ReadPageAsync(connectionString, filter, cancellationToken);
            return page with { Authority = authority, SyncState = syncState };
        }
        catch (Exception exception) when (exception is SqlException or InvalidOperationException)
        {
            throw ReplicaUnavailable(syncState, exception);
        }
    }

    /// <summary>
    /// نسخة الزبائن للحاسوب التابع دون اتصال (21 ديسمبر 2026): صفحات مرتبة بمعرّف الزبون (after)،
    /// مع الأسعار الاستثنائية الفعالة اليوم. الرصيد والنقاط لا تُرسل (تحتاج المركز).
    /// </summary>
    public async Task<OfflineCustomerPage> OfflineSnapshotPageAsync(Guid? after, int take, CancellationToken cancellationToken)
    {
        take = take is < 1 or > OfflineCustomerPage.MaxTake ? OfflineCustomerPage.MaxTake : take;
        var (connectionString, _, _) = await CustomerReadTargetAsync(cancellationToken);
        await using var connection = new SqlConnection(connectionString);
        await connection.OpenAsync(cancellationToken);
        var businessId = await BusinessIdAsync(connection, null, cancellationToken);
        await using var command = new SqlCommand(
            """
            SELECT TOP (@take)
                   customer.CustomerID, customer.CustomerNumber, customer.Name, customer.NameSearchStrict, customer.NameSearchLoose,
                   customer.Phone, customer.NormalizedPhone, customer.SecondaryNormalizedPhone,
                   customer.CustomerClassificationID, classification.Name, customer.PriceTypeID, priceType.PriceCode,
                   customer.VariableValueDiscountPercent, customer.IsActive, customer.Notes, customer.WhatsAppPhoneE164, customer.PhoneVerificationStatus
            FROM dbo.Customers AS customer
            LEFT JOIN dbo.CustomerClassifications AS classification ON classification.CustomerClassificationID = customer.CustomerClassificationID
            LEFT JOIN dbo.PriceTypes AS priceType ON priceType.PriceTypeID = customer.PriceTypeID
            WHERE customer.BusinessID = @business AND (@after IS NULL OR customer.CustomerID > @after)
            ORDER BY customer.CustomerID;
            """,
            connection);
        command.Parameters.AddWithValue("@take", take);
        command.Parameters.AddWithValue("@business", businessId);
        command.Parameters.AddWithValue("@after", (object?)after ?? DBNull.Value);
        var customers = new List<OfflineCustomer>();
        await using (var reader = await command.ExecuteReaderAsync(cancellationToken))
        {
            while (await reader.ReadAsync(cancellationToken))
            {
                string? Text(int index) => reader.IsDBNull(index) ? null : reader.GetValue(index).ToString();
                customers.Add(new OfflineCustomer(
                    reader.GetGuid(0),
                    Text(1),
                    reader.GetString(2),
                    Text(3) ?? "",
                    Text(4) ?? "",
                    Text(5),
                    Text(6),
                    Text(7),
                    reader.IsDBNull(8) ? null : reader.GetGuid(8),
                    Text(9),
                    reader.IsDBNull(10) ? null : reader.GetGuid(10),
                    Text(11),
                    reader.IsDBNull(12) ? null : reader.GetDecimal(12),
                    reader.GetBoolean(13),
                    Text(14),
                    Text(15),
                    Text(16),
                    []));
            }
        }

        if (customers.Count > 0)
        {
            var ids = string.Join(",", customers.Select((_, index) => $"@c{index}"));
            await using var specials = new SqlCommand(
                $"""
                SELECT CustomerID, CustomerItemSpecialPriceID, ItemID, SpecialPrice, MinimumQuantity, BundlePrice
                FROM dbo.CustomerItemSpecialPrices
                WHERE CustomerID IN ({ids}) AND IsActive = 1
                  AND (ValidFrom IS NULL OR ValidFrom <= SYSUTCDATETIME())
                  AND (ValidTo IS NULL OR ValidTo >= SYSUTCDATETIME());
                """,
                connection);
            for (var index = 0; index < customers.Count; index++)
            {
                specials.Parameters.AddWithValue($"@c{index}", customers[index].CustomerId);
            }

            var byCustomer = new Dictionary<Guid, List<OfflineSpecialPrice>>();
            await using var reader = await specials.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                var customerId = reader.GetGuid(0);
                if (!byCustomer.TryGetValue(customerId, out var list)) byCustomer[customerId] = list = [];
                list.Add(new OfflineSpecialPrice(reader.GetGuid(1), reader.GetGuid(2), reader.GetDecimal(3), reader.GetDecimal(4), reader.GetDecimal(5)));
            }

            customers = customers
                .Select(customer => byCustomer.TryGetValue(customer.CustomerId, out var list) ? customer with { SpecialPrices = list } : customer)
                .ToList();
        }

        return new OfflineCustomerPage(customers, customers.Count == take ? customers[^1].CustomerId : null, businessId);
    }

    public async Task<CustomerRecord?> GetAsync(Guid customerId, CancellationToken cancellationToken)
    {
        try
        {
            await using var branch = new SqlConnection(connections.CreateBranchConnectionString());
            await branch.OpenAsync(cancellationToken);
            var local = await ReadCustomerAsync(branch, null, customerId, cancellationToken);
            if (local is not null)
            {
                return local;
            }
        }
        catch (Exception exception) when (exception is SqlException or InvalidOperationException)
        {
            logger.LogWarning(exception, "Branch customer read failed for {CustomerId}.", customerId);
        }

        try
        {
            var central = await LinkedCentralAsync(cancellationToken);
            if (central is not null)
            {
                await using var connection = new SqlConnection(central.BuildConnectionString(central.DatabaseName));
                await connection.OpenAsync(cancellationToken);
                var centralCustomer = await ReadCustomerAsync(connection, null, customerId, cancellationToken);
                if (centralCustomer is not null)
                {
                    return centralCustomer;
                }
            }
        }
        catch (Exception exception) when (exception is SqlException or InvalidOperationException or System.Security.Cryptography.CryptographicException)
        {
            logger.LogWarning(exception, "Central customer read failed for {CustomerId}.", customerId);
        }

        var (connectionString, _, syncState) = await CustomerReadTargetAsync(cancellationToken);
        try
        {
            await using var connection = new SqlConnection(connectionString);
            await connection.OpenAsync(cancellationToken);
            return await ReadCustomerAsync(connection, null, customerId, cancellationToken);
        }
        catch (Exception exception) when (exception is SqlException or InvalidOperationException)
        {
            throw ReplicaUnavailable(syncState, exception);
        }
    }

    public async Task<CustomerClassificationPage> ListClassificationsAsync(Guid? deviceBusinessId, CancellationToken cancellationToken)
    {
        var central = await LinkedCentralAsync(cancellationToken);
        SqlConnection connection;
        try
        {
            connection = new SqlConnection(central?.BuildConnectionString(central.DatabaseName) ?? connections.CreateBranchConnectionString());
            await connection.OpenAsync(cancellationToken);
        }
        catch (Exception exception) when (central is not null && exception is SqlException or InvalidOperationException)
        {
            // بلا إنترنت: التصنيفات من نسخة الفرع (تصل إليه بالمزامنة) بدل خطأ في شاشة الزبائن.
            logger.LogInformation(exception, "Central customer classifications were not reachable; using the branch copy.");
            connection = new SqlConnection(connections.CreateBranchConnectionString());
            await connection.OpenAsync(cancellationToken);
        }

        await using var _ = connection;
        var businessId = deviceBusinessId ?? await BusinessIdAsync(connection, null, cancellationToken);
        var rows = new List<CustomerClassificationRecord>();
        await using var command = new SqlCommand(
            """
            SELECT CustomerClassificationID, BusinessID, Code, Name, DefaultPriceTypeID,
                   DefaultVariableValueDiscountPercent, IsDefault, IsActive
            FROM dbo.CustomerClassifications
            WHERE BusinessID = @business
            ORDER BY Name, CustomerClassificationID;
            """,
            connection);
        command.Parameters.AddWithValue("@business", businessId);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            rows.Add(ReadClassification(reader));
        }

        return new CustomerClassificationPage(central is null ? BranchAuthority : CentralAuthority, rows);
    }

    public async Task<IReadOnlyList<CustomerPriceTypeRecord>> ListPriceTypesAsync(CancellationToken cancellationToken)
    {
        var connectionString = connections.TryCreateBranchConnectionString();
        var central = await LinkedCentralAsync(cancellationToken);
        connectionString ??= central?.BuildConnectionString(central.DatabaseName);
        if (connectionString is null)
        {
            return [];
        }

        await using var connection = new SqlConnection(connectionString);
        await connection.OpenAsync(cancellationToken);
        var rows = new List<CustomerPriceTypeRecord>();
        await using var command = new SqlCommand(
            "SELECT PriceTypeID, PriceCode, PriceName FROM dbo.PriceTypes WHERE IsActive = 1 ORDER BY SortOrder, PriceCode;",
            connection);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            rows.Add(new CustomerPriceTypeRecord(reader.GetGuid(0), reader.GetString(1), reader.GetString(2)));
        }

        return rows;
    }

    public async Task<CustomerMutationResult> CreateAsync(Guid actorUserId, CustomerWriteRequest? request, CancellationToken cancellationToken)
    {
        var draft = Validate(request, requireVersion: false);
        Guid? claimedCustomerId = null;
        if (request?.PasskeySessionId is Guid passkeySession && passkeySession != Guid.Empty)
        {
            try
            {
                claimedCustomerId = await passkeys.ClaimEnrollmentAsync(passkeySession, actorUserId, draft.WhatsAppPhoneE164 ?? draft.Phone, cancellationToken);
            }
            catch (PasskeyRejectedException exception)
            {
                throw new CustomerMasterException(exception.Message, StatusCodes.Status409Conflict);
            }
        }

        // زبون سُجّل دون اتصال على الحاسوب التابع: بمعرّف الجهاز، و«غير محقق». إن وصل من قبل، يُعاد كما هو.
        var offlineId = XtraPOS.Api.CentralHost.CentralFollowerRoute.Current is not null
            && claimedCustomerId is null
            && request?.OfflineCustomerId is Guid sentId && sentId != Guid.Empty
                ? sentId
                : (Guid?)null;
        if (offlineId is Guid alreadySent && await ExistsAsync(alreadySent, cancellationToken))
        {
            return await MutationAsync(alreadySent, cancellationToken);
        }

        var customerId = claimedCustomerId ?? offlineId ?? Guid.NewGuid();
        var membershipVerified = await MembershipAllowsSaveAsync(request?.MembershipAttemptId, cancellationToken);
        await WriteAsync(
            actorUserId,
            customerId,
            async (connection, transaction) =>
            {
                await EnsureActorAsync(connection, transaction, actorUserId, cancellationToken);
                var businessId = await BusinessIdAsync(connection, transaction, cancellationToken);
                var writeDraft = draft with
                {
                    PriceTypeId = await ResolveWritePriceTypeAsync(connection, transaction, draft.PriceTypeId, cancellationToken),
                    ClassificationId = await ResolveWriteClassificationAsync(connection, transaction, draft.ClassificationId, cancellationToken),
                };
                await EnsurePriceTypeAsync(connection, transaction, writeDraft.PriceTypeId, cancellationToken);
                await EnsureClassificationAsync(connection, transaction, businessId, writeDraft.ClassificationId, cancellationToken);
                await EnsureCustomerNumberAvailableAsync(connection, transaction, businessId, writeDraft.CustomerNumber, cancellationToken);
                var verifiedPhone = claimedCustomerId is null && !membershipVerified && offlineId is null && request?.WithoutElectronicId != true
                    ? await LockRegistrationAsync(connection, transaction, request, businessId, draft.CustomerNumber, draft.WhatsAppPhoneE164, cancellationToken)
                    : null;
                await using var command = Command(
                    connection,
                    transaction,
                    """
                    INSERT INTO dbo.Customers (
                        CustomerID, BusinessID, CustomerNumber, Name, NameSearchStrict, NameSearchLoose, Phone, NormalizedPhone,
                        SecondaryPhone, SecondaryNormalizedPhone, CustomerClassificationID, PriceTypeID,
                        VariableValueDiscountPercent, IsActive, Notes, WhatsAppPhoneE164, PhoneVerificationStatus, PhoneVerifiedAt, PhoneVerifiedE164, WhatsAppOptInAt,
                        CreatedAt, UpdatedAt)
                    VALUES (
                        @id, @business, @number, @name, @nameStrict, @nameLoose, @phone, @normalized,
                        @secondaryPhone, @secondaryNormalized, @classification, @priceType,
                        @discount, @active, @notes, @whatsApp, @phoneStatus, CASE WHEN @phoneStatus = N'Verified' THEN SYSUTCDATETIME() ELSE NULL END, @verifiedPhone, CASE WHEN @consent = 1 THEN SYSUTCDATETIME() ELSE NULL END,
                        SYSUTCDATETIME(), SYSUTCDATETIME());
                    """);
                AddCustomer(command, customerId, businessId, writeDraft);
                command.Parameters.AddWithValue("@phoneStatus", verifiedPhone is null ? "Unverified" : "Verified");
                command.Parameters.AddWithValue("@verifiedPhone", (object?)verifiedPhone ?? DBNull.Value);
                await command.ExecuteNonQueryAsync(cancellationToken);
                if (request?.VerificationId is Guid verificationId && verificationId != Guid.Empty)
                {
                    await LinkRegistrationAsync(connection, transaction, verificationId, customerId, cancellationToken);
                }

                await CustomerItemSpecialPriceService.InsertDraftsAsync(connection, transaction, actorUserId, businessId, customerId, request?.SpecialPrices, cancellationToken);
                await AuditAsync(connection, transaction, actorUserId, customerId, CustomerActions.Created, cancellationToken);
                await LogChangeAsync(connection, transaction, customerId, actorUserId, cancellationToken);
            },
            cancellationToken);
        return await MutationAsync(customerId, cancellationToken);
    }

    /// <summary>أرقام الزبائن النشطين بصورة واحدة (WhatsAppAppOtp.LocalPhone)، لمعرفة صاحب رمز OTP من التطبيق.</summary>
    public async Task<IReadOnlyCollection<string>> MemberPhonesAsync(CancellationToken cancellationToken)
    {
        await using var connection = new SqlConnection(connections.CreateBranchConnectionString());
        await connection.OpenAsync(cancellationToken);
        var businessId = await BusinessIdAsync(connection, null, cancellationToken);
        await using var command = new SqlCommand(
            """
            SELECT c.WhatsAppPhoneE164, c.NormalizedPhone, c.SecondaryNormalizedPhone,
                   CASE WHEN c.CustomerNumber LIKE N'05%' AND LEN(c.CustomerNumber) = 10 THEN c.CustomerNumber END
            FROM dbo.Customers AS c WHERE c.BusinessID = @business AND c.IsActive = 1
            UNION ALL
            SELECT n.PhoneE164, NULL, NULL, NULL
            FROM dbo.CustomerWhatsAppNumbers AS n
            INNER JOIN dbo.Customers AS c ON c.CustomerID = n.CustomerID AND c.IsActive = 1
            WHERE n.BusinessID = @business;
            """,
            connection);
        command.Parameters.AddWithValue("@business", businessId);
        var phones = new HashSet<string>(StringComparer.Ordinal);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            for (var column = 0; column < 4; column++)
            {
                if (!reader.IsDBNull(column) && WhatsAppAppOtp.LocalPhone(reader.GetString(column)) is string phone) phones.Add(phone);
            }
        }

        return phones;
    }

    /// <summary>
    /// الزبون النشط صاحب هذا الرقم (كما وصل من واتسابه): برقم واتسابه المحفوظ أولاً، ثم بهاتفه أو رقم الزبون.
    /// null إن لم يوجد، أو وُجد أكثر من زبون بالدرجة نفسها (فيختار البائع).
    /// </summary>
    public async Task<Guid?> FindByWhatsAppAsync(string phoneE164, CancellationToken cancellationToken)
    {
        var forms = WhatsAppPhoneForms.For(phoneE164);
        await using var connection = new SqlConnection(connections.CreateBranchConnectionString());
        await connection.OpenAsync(cancellationToken);
        var businessId = await BusinessIdAsync(connection, null, cancellationToken);
        await using var command = new SqlCommand(
            """
            SELECT TOP (2) c.CustomerID,
                   CASE WHEN c.WhatsAppPhoneE164 IN (SELECT value FROM OPENJSON(@e164))
                             OR EXISTS (SELECT 1 FROM dbo.CustomerWhatsAppNumbers AS n WHERE n.CustomerID = c.CustomerID AND n.PhoneE164 IN (SELECT value FROM OPENJSON(@e164)))
                        THEN 0 ELSE 1 END AS MatchRank
            FROM dbo.Customers AS c
            WHERE c.BusinessID = @business AND c.IsActive = 1
              AND (c.WhatsAppPhoneE164 IN (SELECT value FROM OPENJSON(@e164))
                   OR EXISTS (SELECT 1 FROM dbo.CustomerWhatsAppNumbers AS n WHERE n.CustomerID = c.CustomerID AND n.PhoneE164 IN (SELECT value FROM OPENJSON(@e164)))
                   OR c.NormalizedPhone IN (SELECT value FROM OPENJSON(@phones))
                   OR c.SecondaryNormalizedPhone IN (SELECT value FROM OPENJSON(@phones))
                   OR c.CustomerNumber IN (SELECT value FROM OPENJSON(@numbers)))
            ORDER BY MatchRank, c.CustomerID;
            """,
            connection);
        command.Parameters.AddWithValue("@business", businessId);
        command.Parameters.AddWithValue("@e164", System.Text.Json.JsonSerializer.Serialize(forms.E164));
        command.Parameters.AddWithValue("@phones", System.Text.Json.JsonSerializer.Serialize(forms.Phones));
        command.Parameters.AddWithValue("@numbers", System.Text.Json.JsonSerializer.Serialize(forms.CustomerNumbers));
        var found = new List<(Guid Id, int Rank)>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken)) found.Add((reader.GetGuid(0), reader.GetInt32(1)));
        if (found.Count == 0) return null;
        return found.Count == 1 || found[0].Rank < found[1].Rank ? found[0].Id : null;
    }

    /// <summary>
    /// زبون مسجل من قبل أرسل من رقمه المعروف عندنا ولم يُحفظ له واتساب محقق بعد (قرار المالك 25 ديسمبر 2026:
    /// المسجلون يُعتمدون تلقائياً من أول رسالة، دون «ربط بزبون»).
    /// </summary>
    public async Task<bool> NeedsWhatsAppConfirmAsync(Guid customerId, string phoneE164, CancellationToken cancellationToken)
    {
        await using var connection = new SqlConnection(connections.CreateBranchConnectionString());
        await connection.OpenAsync(cancellationToken);
        await using var command = new SqlCommand(
            """
            SELECT (SELECT COUNT(*) FROM dbo.Customers
                    WHERE CustomerID = @id AND PhoneVerificationStatus = N'Verified'
                      AND WhatsAppPhoneE164 IN (SELECT value FROM OPENJSON(@e164)))
                 + (SELECT COUNT(*) FROM dbo.CustomerWhatsAppNumbers
                    WHERE CustomerID = @id AND PhoneE164 IN (SELECT value FROM OPENJSON(@e164)));
            """,
            connection);
        command.Parameters.AddWithValue("@id", customerId);
        command.Parameters.AddWithValue("@e164", System.Text.Json.JsonSerializer.Serialize(WhatsAppPhoneForms.For(phoneE164).E164));
        return Convert.ToInt32(await command.ExecuteScalarAsync(cancellationToken)) == 0;
    }

    /// <summary>«ربط بزبون موجود»: رقم الواتساب الذي أرسل منه الزبون يُحفظ له رقماً محققاً. الطلب يُستعمل مرة واحدة.</summary>
    public async Task<CustomerMutationResult> LinkVerifiedPhoneAsync(Guid actorUserId, Guid customerId, Guid verificationId, CancellationToken cancellationToken)
    {
        await WriteAsync(
            actorUserId,
            customerId,
            async (connection, transaction) =>
            {
                await EnsureActorAsync(connection, transaction, actorUserId, cancellationToken);
                var existing = await ReadCustomerAsync(connection, transaction, customerId, cancellationToken)
                    ?? throw new CustomerMasterException("الزبون غير موجود.", StatusCodes.Status404NotFound);
                await using var read = Command(
                    connection,
                    transaction,
                    """
                    SELECT DestinationE164
                    FROM dbo.CustomerPhoneVerificationChallenges WITH (UPDLOCK, ROWLOCK)
                    WHERE VerificationID = @id AND BusinessID = @business AND CustomerID IS NULL
                      AND Status = N'Verified' AND VerifiedAt >= DATEADD(MINUTE, -30, SYSUTCDATETIME());
                    """);
                read.Parameters.AddWithValue("@id", verificationId);
                read.Parameters.AddWithValue("@business", existing.BusinessId);
                var phone = await read.ExecuteScalarAsync(cancellationToken) as string
                    ?? throw new CustomerMasterException("انتهت مهلة رسالة الزبون. اطلب منه أن يرسلها مرة أخرى.", StatusCodes.Status409Conflict);
                var local = WhatsAppPhoneForms.For(phone).Local;
                await using var command = Command(
                    connection,
                    transaction,
                    """
                    UPDATE dbo.Customers
                    SET WhatsAppPhoneE164 = CASE WHEN WhatsAppPhoneE164 IS NOT NULL AND PhoneVerificationStatus = N'Verified' THEN WhatsAppPhoneE164 ELSE @phone END,
                        Phone = CASE WHEN NULLIF(LTRIM(RTRIM(ISNULL(Phone, N''))), N'') IS NULL THEN @local ELSE Phone END,
                        NormalizedPhone = CASE WHEN NULLIF(LTRIM(RTRIM(ISNULL(Phone, N''))), N'') IS NULL THEN @local ELSE NormalizedPhone END,
                        PhoneVerificationStatus = N'Verified',
                        PhoneVerifiedAt = CASE WHEN WhatsAppPhoneE164 IS NOT NULL AND PhoneVerificationStatus = N'Verified' THEN PhoneVerifiedAt ELSE SYSUTCDATETIME() END,
                        PhoneVerifiedE164 = CASE WHEN WhatsAppPhoneE164 IS NOT NULL AND PhoneVerificationStatus = N'Verified' THEN PhoneVerifiedE164 ELSE @phone END,
                        UpdatedAt = SYSUTCDATETIME()
                    WHERE CustomerID = @id;
                    """);
                command.Parameters.AddWithValue("@id", customerId);
                command.Parameters.AddWithValue("@phone", phone);
                command.Parameters.AddWithValue("@local", local);
                await command.ExecuteNonQueryAsync(cancellationToken);
                await SaveWhatsAppNumberAsync(connection, transaction, existing.BusinessId, customerId, phone, "WhatsApp", actorUserId, cancellationToken);
                await LinkRegistrationAsync(connection, transaction, verificationId, customerId, cancellationToken);
                await AuditAsync(connection, transaction, actorUserId, customerId, CustomerActions.Updated, cancellationToken);
                await LogChangeAsync(connection, transaction, customerId, actorUserId, cancellationToken);
            },
            cancellationToken);
        return await MutationAsync(customerId, cancellationToken);
    }

    /// <summary>الرقم يصير لهذا الزبون وحده: صفه عند زبون آخر (بأي المقدمتين) يُنقل إليه.</summary>
    private static async Task SaveWhatsAppNumberAsync(SqlConnection connection, SqlTransaction transaction, Guid businessId, Guid customerId, string phoneE164, string source, Guid? actorUserId, CancellationToken cancellationToken)
    {
        await using var command = Command(
            connection,
            transaction,
            """
            IF EXISTS (SELECT 1 FROM dbo.CustomerWhatsAppNumbers WHERE BusinessID = @business AND CustomerID = @customer AND PhoneE164 IN (SELECT value FROM OPENJSON(@e164)))
                RETURN;
            DELETE FROM dbo.CustomerWhatsAppNumbers WHERE BusinessID = @business AND PhoneE164 IN (SELECT value FROM OPENJSON(@e164));
            INSERT INTO dbo.CustomerWhatsAppNumbers (BusinessID, CustomerID, PhoneE164, Source, AddedByID)
            VALUES (@business, @customer, @phone, @source, @actor);
            """);
        command.Parameters.AddWithValue("@business", businessId);
        command.Parameters.AddWithValue("@customer", customerId);
        command.Parameters.AddWithValue("@phone", phoneE164);
        command.Parameters.AddWithValue("@source", source);
        command.Parameters.AddWithValue("@actor", (object?)actorUserId ?? DBNull.Value);
        command.Parameters.AddWithValue("@e164", System.Text.Json.JsonSerializer.Serialize(WhatsAppPhoneForms.For(phoneE164).E164));
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    /// <summary>
    /// «أرقام واتساب المربوطة» في بطاقة الزبون (المالك 25 ديسمبر 2026): كل الأرقام بلا حد أقصى.
    /// الرقم المحقق المحفوظ في بطاقة الزبون قبل هذا الجدول يُنسخ إليه عند أول عرض.
    /// </summary>
    public async Task<IReadOnlyList<CustomerWhatsAppNumber>> ListWhatsAppNumbersAsync(Guid customerId, CancellationToken cancellationToken)
    {
        await using var connection = new SqlConnection(connections.CreateBranchConnectionString());
        await connection.OpenAsync(cancellationToken);
        await using var command = new SqlCommand(
            """
            INSERT INTO dbo.CustomerWhatsAppNumbers (BusinessID, CustomerID, PhoneE164, Source)
            SELECT c.BusinessID, c.CustomerID, c.WhatsAppPhoneE164, N'WhatsApp'
            FROM dbo.Customers AS c
            WHERE c.CustomerID = @id AND c.WhatsAppPhoneE164 IS NOT NULL AND c.PhoneVerificationStatus = N'Verified'
              AND NOT EXISTS (SELECT 1 FROM dbo.CustomerWhatsAppNumbers AS n WHERE n.BusinessID = c.BusinessID AND n.PhoneE164 = c.WhatsAppPhoneE164);

            SELECT n.NumberID, n.PhoneE164, n.Source, n.AddedAt, COALESCE(NULLIF(u.DisplayName, N''), u.Username)
            FROM dbo.CustomerWhatsAppNumbers AS n
            LEFT JOIN dbo.Users AS u ON u.UserID = n.AddedByID
            WHERE n.CustomerID = @id
            ORDER BY n.NumberID;
            """,
            connection);
        command.Parameters.AddWithValue("@id", customerId);
        var rows = new List<CustomerWhatsAppNumber>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            var phone = reader.GetString(1);
            rows.Add(new CustomerWhatsAppNumber(
                reader.GetInt64(0), phone, WhatsAppPhoneForms.For(phone).Local, reader.GetString(2),
                DateTime.SpecifyKind(reader.GetDateTime(3), DateTimeKind.Utc), reader.IsDBNull(4) ? null : reader.GetString(4)));
        }

        return rows;
    }

    /// <summary>إضافة رقم يدوياً. رقم مربوط بزبون آخر يُرفض باسمه.</summary>
    public async Task<IReadOnlyList<CustomerWhatsAppNumber>> AddWhatsAppNumberAsync(Guid actorUserId, Guid customerId, string? phone, string? countryCode, CancellationToken cancellationToken)
    {
        var formatted = WhatsAppPhoneFormatter.Format(phone, countryCode);
        var forms = System.Text.Json.JsonSerializer.Serialize(WhatsAppPhoneForms.For(formatted.E164).E164);
        await WriteAsync(
            actorUserId,
            customerId,
            async (connection, transaction) =>
            {
                await EnsureActorAsync(connection, transaction, actorUserId, cancellationToken);
                var existing = await ReadCustomerAsync(connection, transaction, customerId, cancellationToken)
                    ?? throw new CustomerMasterException("الزبون غير موجود.", StatusCodes.Status404NotFound);
                await using var owner = Command(
                    connection,
                    transaction,
                    """
                    SELECT TOP (1) c.CustomerID, c.Name
                    FROM dbo.Customers AS c
                    WHERE c.BusinessID = @business
                      AND (c.WhatsAppPhoneE164 IN (SELECT value FROM OPENJSON(@e164))
                           OR EXISTS (SELECT 1 FROM dbo.CustomerWhatsAppNumbers AS n WHERE n.CustomerID = c.CustomerID AND n.PhoneE164 IN (SELECT value FROM OPENJSON(@e164))))
                    ORDER BY CASE WHEN c.CustomerID = @customer THEN 0 ELSE 1 END;
                    """);
                owner.Parameters.AddWithValue("@business", existing.BusinessId);
                owner.Parameters.AddWithValue("@customer", customerId);
                owner.Parameters.AddWithValue("@e164", forms);
                await using (var reader = await owner.ExecuteReaderAsync(cancellationToken))
                {
                    if (await reader.ReadAsync(cancellationToken))
                    {
                        throw new CustomerMasterException(
                            reader.GetGuid(0) == customerId ? "الرقم مضاف لهذا الزبون من قبل." : $"الرقم مربوط بزبون آخر: {reader.GetString(1)}.",
                            StatusCodes.Status409Conflict);
                    }
                }

                await SaveWhatsAppNumberAsync(connection, transaction, existing.BusinessId, customerId, formatted.E164, "Manual", actorUserId, cancellationToken);
                await AuditAsync(connection, transaction, actorUserId, customerId, CustomerActions.Updated, cancellationToken);
            },
            cancellationToken);
        return await ListWhatsAppNumbersAsync(customerId, cancellationToken);
    }

    /// <summary>حذف رقم. إن كان هو الرقم المحقق في بطاقة الزبون يحل مكانه رقم آخر له، وإلا تصير البطاقة بلا واتساب محقق.</summary>
    public async Task<IReadOnlyList<CustomerWhatsAppNumber>> RemoveWhatsAppNumberAsync(Guid actorUserId, Guid customerId, long numberId, CancellationToken cancellationToken)
    {
        // النسخ من بطاقة الزبون أولاً، كي يكون للرقم المحقق القديم صف يُحذف.
        await ListWhatsAppNumbersAsync(customerId, cancellationToken);
        await WriteAsync(
            actorUserId,
            customerId,
            async (connection, transaction) =>
            {
                await EnsureActorAsync(connection, transaction, actorUserId, cancellationToken);
                await using var remove = Command(
                    connection,
                    transaction,
                    "DELETE FROM dbo.CustomerWhatsAppNumbers OUTPUT deleted.PhoneE164 WHERE NumberID = @number AND CustomerID = @customer;");
                remove.Parameters.AddWithValue("@number", numberId);
                remove.Parameters.AddWithValue("@customer", customerId);
                var phone = await remove.ExecuteScalarAsync(cancellationToken) as string
                    ?? throw new CustomerMasterException("الرقم غير موجود.", StatusCodes.Status404NotFound);
                await using var command = Command(
                    connection,
                    transaction,
                    """
                    DECLARE @next nvarchar(20) = (
                        SELECT TOP (1) n.PhoneE164 FROM dbo.CustomerWhatsAppNumbers AS n
                        WHERE n.CustomerID = @customer
                          AND NOT EXISTS (SELECT 1 FROM dbo.Customers AS other WHERE other.BusinessID = n.BusinessID AND other.CustomerID <> @customer AND other.WhatsAppPhoneE164 = n.PhoneE164)
                        ORDER BY n.NumberID DESC);
                    UPDATE dbo.Customers
                    SET WhatsAppPhoneE164 = @next,
                        PhoneVerificationStatus = CASE WHEN @next IS NULL THEN N'Unverified' ELSE N'Verified' END,
                        PhoneVerifiedE164 = @next,
                        PhoneVerifiedAt = CASE WHEN @next IS NULL THEN NULL ELSE ISNULL(PhoneVerifiedAt, SYSUTCDATETIME()) END,
                        UpdatedAt = SYSUTCDATETIME()
                    WHERE CustomerID = @customer AND WhatsAppPhoneE164 IN (SELECT value FROM OPENJSON(@e164));
                    """);
                command.Parameters.AddWithValue("@customer", customerId);
                command.Parameters.AddWithValue("@e164", System.Text.Json.JsonSerializer.Serialize(WhatsAppPhoneForms.For(phone).E164));
                if (await command.ExecuteNonQueryAsync(cancellationToken) > 0)
                {
                    await LogChangeAsync(connection, transaction, customerId, actorUserId, cancellationToken);
                }

                await AuditAsync(connection, transaction, actorUserId, customerId, CustomerActions.Updated, cancellationToken);
            },
            cancellationToken);
        return await ListWhatsAppNumbersAsync(customerId, cancellationToken);
    }

    private async Task<bool> ExistsAsync(Guid customerId, CancellationToken cancellationToken)
    {
        await using var connection = new SqlConnection(connections.CreateBranchConnectionString());
        await connection.OpenAsync(cancellationToken);
        await using var command = new SqlCommand("SELECT COUNT(*) FROM dbo.Customers WHERE CustomerID = @id;", connection);
        command.Parameters.AddWithValue("@id", customerId);
        return Convert.ToInt32(await command.ExecuteScalarAsync(cancellationToken)) > 0;
    }

    public async Task<CustomerMutationResult> UpdateAsync(Guid actorUserId, Guid customerId, CustomerWriteRequest? request, CancellationToken cancellationToken)
    {
        var draft = Validate(request, requireVersion: true);
        await WriteAsync(
            actorUserId,
            customerId,
            async (connection, transaction) =>
            {
                await EnsureActorAsync(connection, transaction, actorUserId, cancellationToken);
                var existing = await ReadCustomerAsync(connection, transaction, customerId, cancellationToken)
                    ?? throw new CustomerMasterException("الزبون غير موجود.", StatusCodes.Status404NotFound);
                draft = await AlignDraftWithWriteTargetAsync(connection, transaction, customerId, existing, draft, cancellationToken);
                var businessId = existing.BusinessId;
                await EnsurePriceTypeAsync(connection, transaction, draft.PriceTypeId, cancellationToken);
                await EnsureClassificationAsync(connection, transaction, businessId, draft.ClassificationId, cancellationToken);
                var verifiedPhone = await UnusedVerificationAsync(connection, transaction, request, businessId, draft.WhatsAppPhoneE164, cancellationToken);
                await using var command = Command(
                    connection,
                    transaction,
                    """
                    UPDATE dbo.Customers
                    SET CustomerNumber = @number,
                        Name = @name,
                        NameSearchStrict = @nameStrict,
                        NameSearchLoose = @nameLoose,
                        Phone = @phone,
                        NormalizedPhone = @normalized,
                        SecondaryPhone = @secondaryPhone,
                        SecondaryNormalizedPhone = @secondaryNormalized,
                        CustomerClassificationID = @classification,
                        PriceTypeID = @priceType,
                        VariableValueDiscountPercent = @discount,
                        IsActive = @active,
                        Notes = @notes,
                        WhatsAppPhoneE164 = @whatsApp,
                        PhoneVerificationStatus = CASE WHEN @verifiedPhone IS NOT NULL THEN N'Verified' WHEN ISNULL(WhatsAppPhoneE164, N'') <> ISNULL(@whatsApp, N'') THEN N'Unverified' ELSE PhoneVerificationStatus END,
                        PhoneVerifiedAt = CASE WHEN @verifiedPhone IS NOT NULL THEN SYSUTCDATETIME() WHEN ISNULL(WhatsAppPhoneE164, N'') <> ISNULL(@whatsApp, N'') THEN NULL ELSE PhoneVerifiedAt END,
                        PhoneVerifiedE164 = CASE WHEN @verifiedPhone IS NOT NULL THEN @verifiedPhone WHEN ISNULL(WhatsAppPhoneE164, N'') <> ISNULL(@whatsApp, N'') THEN NULL ELSE PhoneVerifiedE164 END,
                        WhatsAppOptInAt = CASE WHEN WhatsAppOptInAt IS NULL AND @consent = 1 THEN SYSUTCDATETIME() ELSE WhatsAppOptInAt END,
                        UpdatedAt = SYSUTCDATETIME()
                    WHERE CustomerID = @id AND RowVersion = @version;
                    """);
                AddCustomer(command, customerId, businessId, draft);
                command.Parameters.Add("@version", SqlDbType.Timestamp).Value = draft.RowVersion;
                command.Parameters.Add("@verifiedPhone", SqlDbType.NVarChar, 20).Value = (object?)verifiedPhone ?? DBNull.Value;
                if (await command.ExecuteNonQueryAsync(cancellationToken) != 1)
                {
                    throw await MissingOrConflictAsync(connection, transaction, customerId, cancellationToken);
                }

                if (verifiedPhone is not null)
                {
                    await LinkRegistrationAsync(connection, transaction, request!.VerificationId!.Value, customerId, cancellationToken);
                }

                await AuditAsync(connection, transaction, actorUserId, customerId, CustomerActions.Updated, cancellationToken);
                if (existing.IsActive != draft.IsActive)
                {
                    await AuditAsync(
                        connection,
                        transaction,
                        actorUserId,
                        customerId,
                        draft.IsActive ? CustomerActions.Activated : CustomerActions.Deactivated,
                        cancellationToken);
                }

                await LogChangeAsync(connection, transaction, customerId, actorUserId, cancellationToken);
            },
            cancellationToken);
        return await MutationAsync(customerId, cancellationToken);
    }

    public async Task<CustomerMutationResult> SetActiveAsync(
        Guid actorUserId,
        Guid customerId,
        bool isActive,
        string? rowVersion,
        CancellationToken cancellationToken)
    {
        var version = ParseVersion(rowVersion);
        await WriteAsync(
            actorUserId,
            customerId,
            async (connection, transaction) =>
            {
                await EnsureActorAsync(connection, transaction, actorUserId, cancellationToken);
                await using var command = Command(
                    connection,
                    transaction,
                    """
                    UPDATE dbo.Customers
                    SET IsActive = @active, UpdatedAt = SYSUTCDATETIME()
                    WHERE CustomerID = @id AND RowVersion = @version;
                    """);
                command.Parameters.AddWithValue("@active", isActive);
                command.Parameters.AddWithValue("@id", customerId);
                command.Parameters.Add("@version", SqlDbType.Timestamp).Value = version;
                if (await command.ExecuteNonQueryAsync(cancellationToken) != 1)
                {
                    throw await MissingOrConflictAsync(connection, transaction, customerId, cancellationToken);
                }

                await AuditAsync(
                    connection,
                    transaction,
                    actorUserId,
                    customerId,
                    isActive ? CustomerActions.Activated : CustomerActions.Deactivated,
                    cancellationToken);
                await LogChangeAsync(connection, transaction, customerId, actorUserId, cancellationToken);
            },
            cancellationToken);
        return await MutationAsync(customerId, cancellationToken);
    }

    public async Task DeleteAsync(Guid customerId, CancellationToken cancellationToken)
    {
        await using var branch = new SqlConnection(connections.CreateBranchConnectionString());
        await branch.OpenAsync(cancellationToken);
        if (await HasFinancialActivityAsync(branch, null, customerId, cancellationToken))
        {
            throw new CustomerMasterException("لا يمكن حذف هذا الزبون لوجود حركات مالية أو فواتير مرتبطة به.", StatusCodes.Status409Conflict);
        }

        var removed = false;
        var central = await LinkedCentralAsync(cancellationToken);
        if (central is not null)
        {
            await using var remote = new SqlConnection(central.BuildConnectionString(central.DatabaseName));
            await remote.OpenAsync(cancellationToken);
            await using var transaction = (SqlTransaction)await remote.BeginTransactionAsync(cancellationToken);
            if (await HasFinancialActivityAsync(remote, transaction, customerId, cancellationToken))
            {
                throw new CustomerMasterException("لا يمكن حذف هذا الزبون لوجود حركات مالية أو فواتير مرتبطة به.", StatusCodes.Status409Conflict);
            }

            removed = await RemoveCustomerAsync(remote, transaction, customerId, cancellationToken);
            await transaction.CommitAsync(cancellationToken);
        }

        removed = await RemoveCustomerAsync(branch, null, customerId, cancellationToken) || removed;
        if (!removed)
        {
            throw new CustomerMasterException("الزبون غير موجود.", StatusCodes.Status404NotFound);
        }
    }

    private static readonly string[] FinancialTables =
    [
        "Sales",
        "BranchDebtCollections",
        "BranchCollectionOutbox",
        "BranchFinancialOutbox",
        "CustomerReceivables",
        "CustomerCreditLedger",
    ];

    private static readonly string[] CustomerChildTables =
    [
        "CustomerPasskeyAudit",
        "CustomerPasskeySessions",
        "CustomerPasskeys",
        "CustomerItemSpecialPrices",
        "CustomerPhoneVerificationChallenges",
        "CustomerAdministrationAudit",
        "CustomerCreditPolicies",
    ];

    private static async Task<bool> HasFinancialActivityAsync(SqlConnection connection, SqlTransaction? transaction, Guid customerId, CancellationToken cancellationToken)
    {
        foreach (var table in FinancialTables)
        {
            if (await TableHasCustomerAsync(connection, transaction, table, customerId, cancellationToken))
            {
                return true;
            }
        }

        return false;
    }

    private static async Task<bool> TableHasCustomerAsync(SqlConnection connection, SqlTransaction? transaction, string table, Guid customerId, CancellationToken cancellationToken)
    {
        await using var exists = Command(connection, transaction, "SELECT OBJECT_ID(@name, N'U');");
        exists.Parameters.AddWithValue("@name", "dbo." + table);
        if (await exists.ExecuteScalarAsync(cancellationToken) is null or DBNull)
        {
            return false;
        }

        await using var command = Command(connection, transaction, $"SELECT CASE WHEN EXISTS (SELECT 1 FROM dbo.{table} WHERE CustomerID = @id) THEN 1 ELSE 0 END;");
        command.Parameters.AddWithValue("@id", customerId);
        return Convert.ToInt32(await command.ExecuteScalarAsync(cancellationToken)) == 1;
    }

    private static async Task<bool> RemoveCustomerAsync(SqlConnection connection, SqlTransaction? transaction, Guid customerId, CancellationToken cancellationToken)
    {
        await using var exists = Command(connection, transaction, "SELECT COUNT(*) FROM dbo.Customers WHERE CustomerID = @id;");
        exists.Parameters.AddWithValue("@id", customerId);
        if (Convert.ToInt32(await exists.ExecuteScalarAsync(cancellationToken)) != 1)
        {
            return false;
        }

        foreach (var table in CustomerChildTables)
        {
            await using var tableExists = Command(connection, transaction, "SELECT OBJECT_ID(@name, N'U');");
            tableExists.Parameters.AddWithValue("@name", "dbo." + table);
            if (await tableExists.ExecuteScalarAsync(cancellationToken) is null or DBNull)
            {
                continue;
            }

            await using var deleteChild = Command(connection, transaction, $"DELETE FROM dbo.{table} WHERE CustomerID = @id;");
            deleteChild.Parameters.AddWithValue("@id", customerId);
            await deleteChild.ExecuteNonQueryAsync(cancellationToken);
        }

        await using var delete = Command(connection, transaction, "DELETE FROM dbo.Customers WHERE CustomerID = @id;");
        delete.Parameters.AddWithValue("@id", customerId);
        await delete.ExecuteNonQueryAsync(cancellationToken);
        return true;
    }

    private async Task WriteAsync(
        Guid actorUserId,
        Guid customerId,
        Func<SqlConnection, SqlTransaction, Task> change,
        CancellationToken cancellationToken)
    {
        var central = await LinkedCentralAsync(cancellationToken);
        try
        {
            await using var branch = new SqlConnection(connections.CreateBranchConnectionString());
            await branch.OpenAsync(cancellationToken);
            await using var transaction = (SqlTransaction)await branch.BeginTransactionAsync(cancellationToken);
            await change(branch, transaction);
            if (central is not null)
            {
                await EnqueueCustomerRelayAsync(branch, transaction, actorUserId, customerId, cancellationToken);
            }

            await transaction.CommitAsync(cancellationToken);
        }
        catch (CustomerMasterException)
        {
            throw;
        }
        catch (SqlException exception) when (exception.Number is 2601 or 2627)
        {
            throw UniqueMessage(exception);
        }
        catch (SqlException exception) when (exception.Number == 547)
        {
            logger.LogWarning(exception, "Customer save was rejected by SQL {SqlNumber}.", exception.Number);
            DiagnosticLog.Write(environment, "customer-save", "sql-547 " + exception.Message);
            throw new CustomerMasterException(ConstraintMessage(exception));
        }
        catch (SqlException exception)
        {
            logger.LogWarning("Customer save failed with SQL {SqlNumber} for {CustomerId}.", exception.Number, customerId);
            throw new CustomerMasterException("تعذر حفظ بيانات الزبون.", StatusCodes.Status503ServiceUnavailable);
        }

        logger.LogInformation("Customer master change completed for {CustomerId} by {ActorUserId}.", customerId, actorUserId);
    }

    private static async Task EnqueueCustomerRelayAsync(SqlConnection branch, SqlTransaction transaction, Guid actorUserId, Guid customerId, CancellationToken cancellationToken)
    {
        await using var table = new SqlCommand("SELECT OBJECT_ID(N'dbo.BranchOperationLog', N'U');", branch, transaction);
        if (await table.ExecuteScalarAsync(cancellationToken) is null or DBNull)
        {
            return;
        }

        await using var branchId = new SqlCommand("SELECT TOP (1) BranchID FROM dbo.Branches;", branch, transaction);
        var origin = await branchId.ExecuteScalarAsync(cancellationToken) is Guid id ? id : Guid.Empty;
        await using var name = new SqlCommand("SELECT Name FROM dbo.Customers WHERE CustomerID = @id;", branch, transaction);
        name.Parameters.AddWithValue("@id", customerId);
        var customerName = await name.ExecuteScalarAsync(cancellationToken) as string ?? "";
        await XtraPOS.Api.Operations.BranchOperationLog.EnqueueAsync(branch, transaction, new XtraPOS.Api.Operations.BranchOperationDraft(
            Guid.NewGuid(),
            "CustomerUpsert",
            customerId.ToString("N"),
            string.IsNullOrWhiteSpace(customerName) ? "حفظ زبون" : "حفظ زبون " + customerName,
            "Customers",
            customerId,
            origin,
            actorUserId,
            null), cancellationToken);
    }

    public async Task ReapplyBranchCopyAsync(Guid customerId, CancellationToken cancellationToken)
    {
        var central = await LinkedCentralAsync(cancellationToken)
            ?? throw new CustomerMasterException("لا توجد إدارة مركزية مرتبطة.", StatusCodes.Status503ServiceUnavailable);
        await CopyToBranchAsync(central, customerId, cancellationToken);
    }

    private async Task CopyToBranchAsync(SqlEndpointSettings central, Guid customerId, CancellationToken cancellationToken)
    {
        Exception? last = null;
        for (var attempt = 0; attempt < 2; attempt++)
        {
            try
            {
                await CopyOnceAsync(central, customerId, cancellationToken);
                return;
            }
            catch (Exception exception) when (exception is not CustomerMasterException)
            {
                last = exception;
            }
        }

        logger.LogWarning(last, "Branch customer copy failed for {CustomerId}.", customerId);
        throw new CustomerMasterException("تم الحفظ في الإدارة المركزية، وتعذر تحديث نسخة الفرع.", StatusCodes.Status503ServiceUnavailable);
    }

    private async Task CopyOnceAsync(SqlEndpointSettings central, Guid customerId, CancellationToken cancellationToken)
    {
        await using var remote = new SqlConnection(central.BuildConnectionString(central.DatabaseName));
        await remote.OpenAsync(cancellationToken);
        var payload = await ReadPayloadAsync(remote, null, customerId, cancellationToken)
            ?? throw new CustomerMasterException("الزبون غير موجود في الإدارة المركزية.", StatusCodes.Status503ServiceUnavailable);
        var audits = new List<(Guid AuditId, Guid ActorUserId, string Action, DateTime OccurredAt)>();
        await using (var audit = new SqlCommand(
            "SELECT AuditID, ActorUserID, Action, OccurredAt FROM dbo.CustomerAdministrationAudit WHERE CustomerID = @id;",
            remote))
        {
            audit.Parameters.AddWithValue("@id", customerId);
            await using var reader = await audit.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                audits.Add((reader.GetGuid(0), reader.GetGuid(1), reader.GetString(2), reader.GetDateTime(3)));
            }
        }

        await using var branch = new SqlConnection(connections.CreateBranchConnectionString());
        await branch.OpenAsync(cancellationToken);
        await using var transaction = (SqlTransaction)await branch.BeginTransactionAsync(cancellationToken);
        await CentralChangeApply.ApplyAsync(branch, transaction, "Customers", customerId, CentralChangeApply.Serialize(payload), cancellationToken, authoritative: true);
        foreach (var audit in audits)
        {
            await using var insert = Command(
                branch,
                transaction,
                """
                IF NOT EXISTS (SELECT 1 FROM dbo.CustomerAdministrationAudit WHERE AuditID = @id)
                    INSERT INTO dbo.CustomerAdministrationAudit (AuditID, ActorUserID, CustomerID, Action, OccurredAt)
                    VALUES (@id, @actor, @customer, @action, @occurred);
                """);
            insert.Parameters.AddWithValue("@id", audit.AuditId);
            insert.Parameters.AddWithValue("@actor", audit.ActorUserId);
            insert.Parameters.AddWithValue("@customer", customerId);
            insert.Parameters.AddWithValue("@action", audit.Action);
            insert.Parameters.AddWithValue("@occurred", audit.OccurredAt);
            await insert.ExecuteNonQueryAsync(cancellationToken);
        }

        await transaction.CommitAsync(cancellationToken);
    }

    private async Task<CustomerMutationResult> MutationAsync(Guid customerId, CancellationToken cancellationToken)
    {
        var customer = await GetAsync(customerId, cancellationToken)
            ?? throw new CustomerMasterException("الزبون غير موجود.", StatusCodes.Status404NotFound);
        try
        {
            var central = await LinkedCentralAsync(cancellationToken);
            var connectionString = central?.BuildConnectionString(central.DatabaseName) ?? connections.CreateBranchConnectionString();
            await using var connection = new SqlConnection(connectionString);
            await connection.OpenAsync(cancellationToken);
            var warning = await DuplicateWarningAsync(connection, null, customer, cancellationToken);
            return new CustomerMutationResult(customer, warning);
        }
        catch (Exception exception) when (exception is SqlException or InvalidOperationException or System.Security.Cryptography.CryptographicException)
        {
            await using var branch = new SqlConnection(connections.CreateBranchConnectionString());
            await branch.OpenAsync(cancellationToken);
            var warning = await DuplicateWarningAsync(branch, null, customer, cancellationToken);
            return new CustomerMutationResult(customer, warning);
        }
    }

    private static async Task<CustomerPage> ReadPageAsync(string connectionString, CustomerListFilter filter, CancellationToken cancellationToken)
    {
        var page = filter.Page < 1 ? 1 : filter.Page;
        var pageSize = filter.PageSize is < 1 or > 100 ? 50 : filter.PageSize;
        await using var connection = new SqlConnection(connectionString);
        await connection.OpenAsync(cancellationToken);
        var businessId = await BusinessIdAsync(connection, null, cancellationToken);
        var normalized = PhoneNormalizer.Normalize(filter.Search);
        await using var count = new SqlCommand(FilterSql("SELECT COUNT(*)") + ";", connection);
        AddFilter(count, businessId, filter, normalized);
        var total = (int)(await count.ExecuteScalarAsync(cancellationToken) ?? 0);
        await using var command = new SqlCommand(
            FilterSql(
                """
                SELECT customer.CustomerID, customer.BusinessID, customer.CustomerNumber, customer.Name, customer.Phone, customer.NormalizedPhone,
                       customer.SecondaryPhone, customer.SecondaryNormalizedPhone, customer.CustomerClassificationID, customer.PriceTypeID,
                       customer.VariableValueDiscountPercent, customer.IsActive, customer.Notes, customer.RowVersion,
                       classification.Name, priceType.PriceCode, customer.WhatsAppPhoneE164, customer.PhoneVerificationStatus
                """) + """
                ORDER BY CASE
                    WHEN @exact IS NOT NULL AND customer.CustomerNumber = @exact THEN 0
                    WHEN @normalized IS NOT NULL AND (customer.NormalizedPhone = @normalized OR customer.SecondaryNormalizedPhone = @normalized) THEN 1
                    WHEN @exact IS NOT NULL AND customer.Name = @exact THEN 2
                    WHEN @strict <> N'' AND customer.NameSearchStrict = @strict THEN 3
                    WHEN @strictPrefix IS NOT NULL AND customer.NameSearchStrict LIKE @strictPrefix THEN 4
                    WHEN @strictLike IS NOT NULL AND customer.NameSearchStrict LIKE @strictLike THEN 5
                    ELSE 6
                END, customer.Name, customer.CustomerID
                OFFSET @offset ROWS FETCH NEXT @pageSize ROWS ONLY;
                """,
            connection);
        AddFilter(command, businessId, filter, normalized);
        command.Parameters.AddWithValue("@offset", (page - 1) * pageSize);
        command.Parameters.AddWithValue("@pageSize", pageSize);
        var rows = new List<CustomerRecord>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            rows.Add(ReadCustomer(reader));
        }

        return new CustomerPage("", total, page, pageSize, rows);
    }

    private static string FilterSql(string select)
    {
        return $"""
            {select}
            FROM dbo.Customers AS customer
            LEFT JOIN dbo.CustomerClassifications AS classification
              ON classification.CustomerClassificationID = customer.CustomerClassificationID
            LEFT JOIN dbo.PriceTypes AS priceType
              ON priceType.PriceTypeID = customer.PriceTypeID
            WHERE customer.BusinessID = @business
              AND (@active IS NULL OR customer.IsActive = @active)
              AND (@classification IS NULL OR customer.CustomerClassificationID = @classification)
              AND (@priceType IS NULL OR customer.PriceTypeID = @priceType)
              AND (@search IS NULL
                    OR customer.Name LIKE @search
                    OR customer.NameSearchStrict = @strict
                    OR customer.NameSearchStrict LIKE @strictPrefix
                    OR customer.NameSearchStrict LIKE @strictLike
                    OR customer.NameSearchLoose LIKE @looseLike
                    OR customer.CustomerNumber LIKE @search
                    OR customer.Phone LIKE @search
                    OR customer.SecondaryPhone LIKE @search
                    OR (@normalized IS NOT NULL AND (customer.NormalizedPhone = @normalized OR customer.SecondaryNormalizedPhone = @normalized)))
            """;
    }

    private static void AddFilter(SqlCommand command, Guid businessId, CustomerListFilter filter, string? normalized)
    {
        command.Parameters.AddWithValue("@business", businessId);
        command.Parameters.AddWithValue("@active", (object?)filter.IsActive ?? DBNull.Value);
        command.Parameters.AddWithValue("@classification", (object?)filter.ClassificationId ?? DBNull.Value);
        command.Parameters.AddWithValue("@priceType", (object?)filter.PriceTypeId ?? DBNull.Value);
        var exact = string.IsNullOrWhiteSpace(filter.Search) ? null : filter.Search.Trim();
        var strict = ArabicSearchNormalizer.NormalizeStrict(exact);
        var loose = ArabicSearchNormalizer.NormalizeLoose(exact);
        command.Parameters.AddWithValue("@search", (object?)(exact is null ? null : Like(exact)) ?? DBNull.Value);
        command.Parameters.AddWithValue("@exact", (object?)exact ?? DBNull.Value);
        command.Parameters.AddWithValue("@strict", strict);
        command.Parameters.AddWithValue("@strictPrefix", strict.Length == 0 ? DBNull.Value : strict + "%");
        command.Parameters.AddWithValue("@strictLike", strict.Length == 0 ? DBNull.Value : "%" + strict + "%");
        command.Parameters.AddWithValue("@looseLike", loose.Length == 0 ? DBNull.Value : "%" + loose + "%");
        command.Parameters.AddWithValue("@normalized", (object?)normalized ?? DBNull.Value);
    }

    private static async Task<CustomerDuplicateWarning?> DuplicateWarningAsync(
        SqlConnection connection,
        SqlTransaction? transaction,
        CustomerRecord customer,
        CancellationToken cancellationToken)
    {
        var phones = new List<string>();
        if (!string.IsNullOrWhiteSpace(customer.NormalizedPhone))
        {
            phones.Add(customer.NormalizedPhone);
        }

        if (!string.IsNullOrWhiteSpace(customer.SecondaryNormalizedPhone)
            && !phones.Contains(customer.SecondaryNormalizedPhone, StringComparer.Ordinal))
        {
            phones.Add(customer.SecondaryNormalizedPhone);
        }

        if (phones.Count == 0)
        {
            return null;
        }

        await using var command = Command(
            connection,
            transaction,
            """
            SELECT CustomerID, Name, CustomerNumber, NormalizedPhone, SecondaryNormalizedPhone
            FROM dbo.Customers
            WHERE BusinessID = @business
              AND CustomerID <> @id
              AND IsActive = 1
              AND (
                    (@primary IS NOT NULL AND (NormalizedPhone = @primary OR SecondaryNormalizedPhone = @primary))
                    OR (@secondary IS NOT NULL AND (NormalizedPhone = @secondary OR SecondaryNormalizedPhone = @secondary)));
            """);
        command.Parameters.AddWithValue("@business", customer.BusinessId);
        command.Parameters.AddWithValue("@id", customer.CustomerId);
        command.Parameters.AddWithValue("@primary", (object?)customer.NormalizedPhone ?? DBNull.Value);
        command.Parameters.AddWithValue("@secondary", (object?)customer.SecondaryNormalizedPhone ?? DBNull.Value);
        var matches = new List<CustomerDuplicateMatch>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            matches.Add(new CustomerDuplicateMatch(
                reader.GetGuid(0),
                reader.GetString(1),
                reader.IsDBNull(2) ? null : reader.GetString(2)));
        }

        return matches.Count == 0 ? null : new CustomerDuplicateWarning(phones, matches);
    }

    private static async Task LogChangeAsync(
        SqlConnection connection,
        SqlTransaction transaction,
        Guid customerId,
        Guid actorUserId,
        CancellationToken cancellationToken)
    {
        await using var exists = Command(connection, transaction, "SELECT OBJECT_ID(N'dbo.SyncChangeLog', N'U');");
        if (await exists.ExecuteScalarAsync(cancellationToken) is null or DBNull)
        {
            return;
        }

        var payload = await ReadPayloadAsync(connection, transaction, customerId, cancellationToken);
        if (payload is null)
        {
            return;
        }

        await using var command = Command(
            connection,
            transaction,
            """
            INSERT INTO dbo.SyncChangeLog (EntityType, EntityId, Operation, Payload, ChangedByUserID)
            VALUES (N'Customers', @id, N'Upsert', @payload, @actor);
            """);
        command.Parameters.AddWithValue("@id", customerId);
        command.Parameters.AddWithValue("@payload", CentralChangeApply.Serialize(payload));
        command.Parameters.AddWithValue("@actor", actorUserId);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    internal static async Task<CustomerSyncPayload?> ReadPayloadAsync(
        SqlConnection connection,
        SqlTransaction? transaction,
        Guid customerId,
        CancellationToken cancellationToken)
    {
        await using var command = Command(
            connection,
            transaction,
            """
            SELECT c.CustomerID, c.BusinessID, c.CustomerNumber, c.Name, c.Phone, c.NormalizedPhone,
                   c.SecondaryPhone, c.SecondaryNormalizedPhone, c.CustomerClassificationID, c.PriceTypeID,
                   price.PriceCode, c.VariableValueDiscountPercent, c.IsActive, c.Notes, c.LegacySource, c.LegacyCustomerKey,
                   c.CreatedAt, c.UpdatedAt,
                   class.CustomerClassificationID, class.BusinessID, class.Code, class.Name, class.DefaultPriceTypeID,
                   classPrice.PriceCode,                    class.DefaultVariableValueDiscountPercent, class.IsDefault, class.IsActive,
                   class.CreatedAt, class.UpdatedAt,
                   c.WhatsAppPhoneE164, c.PhoneVerificationStatus, c.PhoneVerifiedAt, c.PhoneVerifiedE164
            FROM dbo.Customers AS c
            LEFT JOIN dbo.PriceTypes AS price ON price.PriceTypeID = c.PriceTypeID
            LEFT JOIN dbo.CustomerClassifications AS class ON class.CustomerClassificationID = c.CustomerClassificationID
            LEFT JOIN dbo.PriceTypes AS classPrice ON classPrice.PriceTypeID = class.DefaultPriceTypeID
            WHERE c.CustomerID = @id;
            """);
        command.Parameters.AddWithValue("@id", customerId);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken))
        {
            return null;
        }

        CustomerSyncClassification? classification = reader.IsDBNull(18)
            ? null
            : new CustomerSyncClassification(
                reader.GetGuid(18),
                reader.GetGuid(19),
                reader.IsDBNull(20) ? null : reader.GetString(20),
                reader.GetString(21),
                reader.IsDBNull(22) ? null : reader.GetGuid(22),
                reader.IsDBNull(23) ? null : reader.GetString(23),
                reader.GetDecimal(24),
                reader.GetBoolean(25),
                reader.GetBoolean(26),
                reader.GetDateTime(27),
                reader.GetDateTime(28));
        return new CustomerSyncPayload(
            reader.GetGuid(0),
            reader.GetGuid(1),
            reader.IsDBNull(2) ? null : reader.GetString(2),
            reader.GetString(3),
            reader.IsDBNull(4) ? null : reader.GetString(4),
            reader.IsDBNull(5) ? null : reader.GetString(5),
            reader.IsDBNull(6) ? null : reader.GetString(6),
            reader.IsDBNull(7) ? null : reader.GetString(7),
            reader.IsDBNull(8) ? null : reader.GetGuid(8),
            reader.IsDBNull(9) ? null : reader.GetGuid(9),
            reader.IsDBNull(10) ? null : reader.GetString(10),
            reader.GetDecimal(11),
            reader.GetBoolean(12),
            reader.IsDBNull(13) ? null : reader.GetString(13),
            reader.IsDBNull(14) ? null : reader.GetString(14),
            reader.IsDBNull(15) ? null : reader.GetString(15),
            reader.GetDateTime(16),
            reader.GetDateTime(17),
            classification,
            reader.FieldCount > 29 && !reader.IsDBNull(29) ? reader.GetString(29) : null,
            reader.FieldCount > 30 && !reader.IsDBNull(30) ? reader.GetString(30) : null,
            reader.FieldCount > 31 && !reader.IsDBNull(31) ? reader.GetDateTime(31) : null,
            reader.FieldCount > 32 && !reader.IsDBNull(32) ? reader.GetString(32) : null);
    }

    private static CustomerDraft Validate(CustomerWriteRequest? request, bool requireVersion)
    {
        var name = Required(request?.Name, "يرجى إدخال اسم الزبون.", 300);
        var number = Optional(request?.CustomerNumber, 50);
        var phone = Optional(request?.Phone, 50);
        var secondary = Optional(request?.SecondaryPhone, 50);
        var notes = Optional(request?.Notes, 1000);
        string? whatsApp = null;
        var consent = request?.WhatsAppConsent == true;
        var normalized = PhoneNormalizer.Normalize(phone);
        if (!string.IsNullOrWhiteSpace(phone))
        {
            var formatted = WhatsAppPhoneFormatter.Format(phone, request?.WhatsAppCountryCode);
            phone = formatted.LocalNumber;
            normalized = PhoneNormalizer.Normalize(formatted.LocalNumber);
            whatsApp = formatted.E164;
            number ??= formatted.LocalNumber;
        }

        var secondaryNormalized = PhoneNormalizer.Normalize(secondary);
        if (PhoneNormalizer.IsWalkInPlaceholder(normalized) || PhoneNormalizer.IsWalkInPlaceholder(secondaryNormalized))
        {
            throw new CustomerMasterException("لا يُنشأ زبون برقم الهاتف 1. البيع المجهول يبقى بدون زبون.");
        }

        if (normalized?.Length > 50 || secondaryNormalized?.Length > 50)
        {
            throw new CustomerMasterException("رقم الهاتف أطول من الحد المسموح.");
        }

        var discount = decimal.Round(request?.VariableValueDiscountPercent ?? 0m, 4, MidpointRounding.AwayFromZero);
        if (discount < 0m || discount > 100m)
        {
            throw new CustomerMasterException("نسبة خصم القيمة المتغيرة يجب أن تكون بين 0 و 100.");
        }

        var version = requireVersion ? ParseVersion(request?.RowVersion) : [];
        return new CustomerDraft(
            number,
            name,
            phone,
            normalized,
            secondary,
            secondaryNormalized,
            request?.CustomerClassificationId is Guid classification && classification != Guid.Empty ? classification : null,
            request?.PriceTypeId is Guid priceType && priceType != Guid.Empty ? priceType : null,
            discount,
            request?.IsActive ?? true,
            notes,
            version,
            whatsApp,
            consent);
    }

    private static byte[] ParseVersion(string? rowVersion)
    {
        if (string.IsNullOrWhiteSpace(rowVersion))
        {
            throw new CustomerMasterException("إصدار السجل مطلوب لحفظ التعديل.");
        }

        try
        {
            var bytes = Convert.FromBase64String(rowVersion);
            if (bytes.Length != 8)
            {
                throw new CustomerMasterException("إصدار السجل غير صالح.");
            }

            return bytes;
        }
        catch (FormatException)
        {
            throw new CustomerMasterException("إصدار السجل غير صالح.");
        }
    }

    private async Task EnsureActorAsync(SqlConnection connection, SqlTransaction transaction, Guid actorUserId, CancellationToken cancellationToken)
    {
        if (await ActorExistsAsync(connection, transaction, actorUserId, cancellationToken)) return;
        await using var branch = new SqlConnection(connections.CreateBranchConnectionString());
        await branch.OpenAsync(cancellationToken);
        await using var read = new SqlCommand(
            """
            SELECT Username, NormalizedUsername, DisplayName, FullName, EmployeeNumber, PasswordHash, IsActive, MustChangePassword
            FROM dbo.Users WHERE UserID = @id AND IsActive = 1;
            """, branch);
        read.Parameters.AddWithValue("@id", actorUserId);
        await using var reader = await read.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken))
        {
            throw new CustomerMasterException("حسابك غير موجود في جهة حفظ الزبائن.", StatusCodes.Status503ServiceUnavailable);
        }
        var username = reader.GetString(0);
        var normalized = reader.GetString(1);
        var display = reader.GetString(2);
        var fullName = reader.IsDBNull(3) ? null : reader.GetString(3);
        var employee = reader.IsDBNull(4) ? null : reader.GetString(4);
        var passwordHash = reader.GetString(5);
        var active = reader.GetBoolean(6);
        var mustChange = reader.GetBoolean(7);
        await reader.CloseAsync();
        await using var insert = Command(
            connection,
            transaction,
            """
            INSERT INTO dbo.Users
                (UserID, Username, NormalizedUsername, DisplayName, FullName, EmployeeNumber, PasswordHash, IsActive, MustChangePassword, CreatedAt)
            VALUES
                (@id, @username, @normalized, @display, @fullName, @employee, @hash, @active, @mustChange, SYSUTCDATETIME());
            """);
        insert.Parameters.AddWithValue("@id", actorUserId);
        insert.Parameters.AddWithValue("@username", username);
        insert.Parameters.AddWithValue("@normalized", normalized);
        insert.Parameters.AddWithValue("@display", display);
        insert.Parameters.AddWithValue("@fullName", (object?)fullName ?? DBNull.Value);
        insert.Parameters.AddWithValue("@employee", (object?)employee ?? DBNull.Value);
        insert.Parameters.AddWithValue("@hash", passwordHash);
        insert.Parameters.AddWithValue("@active", active);
        insert.Parameters.AddWithValue("@mustChange", mustChange);
        await insert.ExecuteNonQueryAsync(cancellationToken);
    }

    private static async Task<bool> ActorExistsAsync(SqlConnection connection, SqlTransaction? transaction, Guid actorUserId, CancellationToken cancellationToken)
    {
        await using var command = Command(connection, transaction, "SELECT COUNT(*) FROM dbo.Users WHERE UserID = @id AND IsActive = 1;");
        command.Parameters.AddWithValue("@id", actorUserId);
        return (int)(await command.ExecuteScalarAsync(cancellationToken) ?? 0) == 1;
    }

    private async Task<bool> MembershipAllowsSaveAsync(Guid? attemptId, CancellationToken cancellationToken)
    {
        if (attemptId is not Guid id || id == Guid.Empty)
        {
            DiagnosticLog.Write(environment, "customer-save", "membership attempt missing");
            return false;
        }
        try
        {
            await using var connection = await membership.OpenCentralAsync(cancellationToken);
            await using var command = new SqlCommand(
                """
                SELECT COUNT(*)
                FROM dbo.MembershipAuthAttempts
                WHERE AttemptID = @id AND Status = N'Authenticated' AND ProviderSubject IS NOT NULL AND ExpiresAt > SYSUTCDATETIME();
                """, connection);
            command.Parameters.AddWithValue("@id", id);
            var allowed = (int)(await command.ExecuteScalarAsync(cancellationToken) ?? 0) == 1;
            DiagnosticLog.Write(environment, "customer-save", allowed ? "membership attempt accepted" : "membership attempt rejected");
            return allowed;
        }
        catch (Exception exception)
        {
            DiagnosticLog.Write(environment, "customer-save", "membership lookup " + exception.GetType().Name);
            return false;
        }
    }

    private static async Task<CustomerMasterException> MissingOrConflictAsync(
        SqlConnection connection,
        SqlTransaction transaction,
        Guid customerId,
        CancellationToken cancellationToken)
    {
        await using var command = Command(connection, transaction, "SELECT COUNT(*) FROM dbo.Customers WHERE CustomerID = @id;");
        command.Parameters.AddWithValue("@id", customerId);
        var exists = (int)(await command.ExecuteScalarAsync(cancellationToken) ?? 0) == 1;
        return exists
            ? new CustomerMasterException("تم تعديل الزبون من جهة أخرى. أعد التحميل ثم حاول مرة أخرى.", StatusCodes.Status409Conflict)
            : new CustomerMasterException("الزبون غير موجود.", StatusCodes.Status404NotFound);
    }

    private async Task<CustomerDraft> AlignDraftWithWriteTargetAsync(
        SqlConnection connection,
        SqlTransaction transaction,
        Guid customerId,
        CustomerRecord existing,
        CustomerDraft draft,
        CancellationToken cancellationToken)
    {
        var priceTypeId = await ResolveWritePriceTypeAsync(connection, transaction, draft.PriceTypeId, cancellationToken);
        var classificationId = await ResolveWriteClassificationAsync(connection, transaction, draft.ClassificationId, cancellationToken);
        var version = await ResolveWriteVersionAsync(customerId, existing.RowVersion, draft.RowVersion, cancellationToken);
        return draft with { PriceTypeId = priceTypeId, ClassificationId = classificationId, RowVersion = version };
    }

    private async Task<Guid?> ResolveWritePriceTypeAsync(
        SqlConnection connection,
        SqlTransaction transaction,
        Guid? priceTypeId,
        CancellationToken cancellationToken)
    {
        if (priceTypeId is null)
        {
            return null;
        }

        if (!string.IsNullOrWhiteSpace(await PriceCodeAsync(connection, transaction, priceTypeId.Value, cancellationToken)))
        {
            return priceTypeId;
        }

        var code = await PriceCodeFromOtherDatabaseAsync(priceTypeId.Value, cancellationToken);
        if (string.IsNullOrWhiteSpace(code))
        {
            throw new CustomerMasterException("التسعيرة المحددة غير صالحة.");
        }

        return await PriceTypeIdByCodeAsync(connection, transaction, code, cancellationToken)
            ?? throw new CustomerMasterException("التسعيرة المحددة غير صالحة.");
    }

    private async Task<Guid?> ResolveWriteClassificationAsync(
        SqlConnection connection,
        SqlTransaction transaction,
        Guid? classificationId,
        CancellationToken cancellationToken)
    {
        if (classificationId is null)
        {
            return null;
        }

        var businessId = await BusinessIdAsync(connection, transaction, cancellationToken);
        if (await ClassificationExistsAsync(connection, transaction, businessId, classificationId.Value, cancellationToken))
        {
            return classificationId;
        }

        string? name = null;
        try
        {
            await using var branch = new SqlConnection(connections.CreateBranchConnectionString());
            await branch.OpenAsync(cancellationToken);
            name = await ClassificationNameAsync(branch, null, classificationId.Value, cancellationToken);
        }
        catch (SqlException exception)
        {
            logger.LogWarning(exception, "Could not resolve customer classification {ClassificationId} from the branch database.", classificationId);
        }

        if (string.IsNullOrWhiteSpace(name))
        {
            throw new CustomerMasterException("نوع الزبون غير صالح.");
        }

        return await ClassificationIdByNameAsync(connection, transaction, businessId, name, cancellationToken)
            ?? throw new CustomerMasterException("نوع الزبون غير صالح.");
    }

    private static async Task<bool> ClassificationExistsAsync(
        SqlConnection connection,
        SqlTransaction? transaction,
        Guid businessId,
        Guid classificationId,
        CancellationToken cancellationToken)
    {
        await using var command = Command(
            connection,
            transaction,
            "SELECT COUNT(*) FROM dbo.CustomerClassifications WHERE CustomerClassificationID = @id AND BusinessID = @business;");
        command.Parameters.AddWithValue("@id", classificationId);
        command.Parameters.AddWithValue("@business", businessId);
        return (int)(await command.ExecuteScalarAsync(cancellationToken) ?? 0) == 1;
    }

    private static async Task<string?> ClassificationNameAsync(
        SqlConnection connection,
        SqlTransaction? transaction,
        Guid classificationId,
        CancellationToken cancellationToken)
    {
        await using var command = Command(
            connection,
            transaction,
            "SELECT Name FROM dbo.CustomerClassifications WHERE CustomerClassificationID = @id;");
        command.Parameters.AddWithValue("@id", classificationId);
        return await command.ExecuteScalarAsync(cancellationToken) as string;
    }

    private static async Task<Guid?> ClassificationIdByNameAsync(
        SqlConnection connection,
        SqlTransaction transaction,
        Guid businessId,
        string name,
        CancellationToken cancellationToken)
    {
        await using var command = Command(
            connection,
            transaction,
            """
            SELECT TOP (1) CustomerClassificationID
            FROM dbo.CustomerClassifications
            WHERE BusinessID = @business AND Name = @name
            ORDER BY IsActive DESC, CustomerClassificationID;
            """);
        command.Parameters.AddWithValue("@business", businessId);
        command.Parameters.AddWithValue("@name", name);
        var value = await command.ExecuteScalarAsync(cancellationToken);
        return value is Guid classificationId ? classificationId : null;
    }

    private async Task<byte[]> ResolveWriteVersionAsync(
        Guid customerId,
        string currentVersion,
        byte[] submitted,
        CancellationToken cancellationToken)
    {
        var current = ParseVersion(currentVersion);
        if (current.AsSpan().SequenceEqual(submitted))
        {
            return submitted;
        }

        await using var branch = new SqlConnection(connections.CreateBranchConnectionString());
        await branch.OpenAsync(cancellationToken);
        var replica = await ReadCustomerAsync(branch, null, customerId, cancellationToken);
        if (replica is not null && ParseVersion(replica.RowVersion).AsSpan().SequenceEqual(submitted))
        {
            return current;
        }

        throw new CustomerMasterException("تم تعديل الزبون من جهة أخرى. أعد التحميل ثم حاول مرة أخرى.", StatusCodes.Status409Conflict);
    }

    private async Task<string?> PriceCodeFromOtherDatabaseAsync(Guid priceTypeId, CancellationToken cancellationToken)
    {
        var candidates = new List<string>();
        var central = await LinkedCentralAsync(cancellationToken);
        if (central is not null)
        {
            candidates.Add(central.BuildConnectionString(central.DatabaseName));
        }

        var branch = connections.TryCreateBranchConnectionString();
        if (branch is not null)
        {
            candidates.Add(branch);
        }

        foreach (var connectionString in candidates)
        {
            try
            {
                await using var connection = new SqlConnection(connectionString);
                await connection.OpenAsync(cancellationToken);
                var code = await PriceCodeAsync(connection, null, priceTypeId, cancellationToken);
                if (!string.IsNullOrWhiteSpace(code))
                {
                    return code;
                }
            }
            catch (SqlException exception)
            {
                logger.LogWarning(exception, "Could not resolve customer price type {PriceTypeId}.", priceTypeId);
            }
        }

        return null;
    }

    private static async Task<string?> PriceCodeAsync(
        SqlConnection connection,
        SqlTransaction? transaction,
        Guid priceTypeId,
        CancellationToken cancellationToken)
    {
        await using var command = Command(
            connection,
            transaction,
            "SELECT PriceCode FROM dbo.PriceTypes WHERE PriceTypeID = @id AND IsActive = 1;");
        command.Parameters.AddWithValue("@id", priceTypeId);
        return await command.ExecuteScalarAsync(cancellationToken) as string;
    }

    private static async Task<Guid?> PriceTypeIdByCodeAsync(
        SqlConnection connection,
        SqlTransaction transaction,
        string priceCode,
        CancellationToken cancellationToken)
    {
        await using var command = Command(
            connection,
            transaction,
            "SELECT PriceTypeID FROM dbo.PriceTypes WHERE PriceCode = @code AND IsActive = 1;");
        command.Parameters.AddWithValue("@code", priceCode);
        var value = await command.ExecuteScalarAsync(cancellationToken);
        return value is Guid priceTypeId ? priceTypeId : null;
    }

    private static async Task EnsurePriceTypeAsync(
        SqlConnection connection,
        SqlTransaction transaction,
        Guid? priceTypeId,
        CancellationToken cancellationToken)
    {
        if (priceTypeId is null)
        {
            return;
        }

        await using var command = Command(
            connection,
            transaction,
            "SELECT PriceCode FROM dbo.PriceTypes WHERE PriceTypeID = @id AND IsActive = 1;");
        command.Parameters.AddWithValue("@id", priceTypeId.Value);
        var code = await command.ExecuteScalarAsync(cancellationToken) as string;
        if (string.IsNullOrWhiteSpace(code))
        {
            throw new CustomerMasterException("التسعيرة المحددة غير صالحة.");
        }

        if (string.Equals(code, "Cost", StringComparison.OrdinalIgnoreCase))
        {
            throw new CustomerMasterException("لا يُستخدم نوع السعر Cost للزبائن.");
        }
    }

    private static async Task EnsureClassificationAsync(
        SqlConnection connection,
        SqlTransaction transaction,
        Guid businessId,
        Guid? classificationId,
        CancellationToken cancellationToken)
    {
        if (classificationId is null)
        {
            return;
        }

        await using var command = Command(
            connection,
            transaction,
            """
            SELECT COUNT(*)
            FROM dbo.CustomerClassifications
            WHERE CustomerClassificationID = @id AND BusinessID = @business;
            """);
        command.Parameters.AddWithValue("@id", classificationId.Value);
        command.Parameters.AddWithValue("@business", businessId);
        if ((int)(await command.ExecuteScalarAsync(cancellationToken) ?? 0) != 1)
        {
            throw new CustomerMasterException("نوع الزبون غير صالح.");
        }
    }

    private static async Task<Guid> BusinessIdAsync(SqlConnection connection, SqlTransaction? transaction, CancellationToken cancellationToken)
    {
        if (XtraPOS.Api.CentralHost.CentralFollowerRoute.Setting("BusinessID") is Guid follower) return follower;
        await using (var setting = Command(
            connection,
            transaction,
            "SELECT SettingValue FROM dbo.SystemSettings WHERE SettingKey = N'BusinessID';"))
        {
            var value = await setting.ExecuteScalarAsync(cancellationToken) as string;
            if (Guid.TryParse(value, out var configured))
            {
                return configured;
            }
        }

        await using var command = Command(
            connection,
            transaction,
            "SELECT TOP (1) BusinessID FROM dbo.Businesses WHERE IsActive = 1 ORDER BY CreatedAt, BusinessID;");
        var business = await command.ExecuteScalarAsync(cancellationToken);
        if (business is not Guid businessId)
        {
            throw new CustomerMasterException("هوية المنشأة غير متاحة.", StatusCodes.Status503ServiceUnavailable);
        }

        return businessId;
    }

    private static async Task AuditAsync(
        SqlConnection connection,
        SqlTransaction transaction,
        Guid actorUserId,
        Guid customerId,
        string action,
        CancellationToken cancellationToken)
    {
        await using var command = Command(
            connection,
            transaction,
            """
            INSERT INTO dbo.CustomerAdministrationAudit (AuditID, ActorUserID, CustomerID, Action, OccurredAt)
            VALUES (@id, @actor, @customer, @action, SYSUTCDATETIME());
            """);
        command.Parameters.AddWithValue("@id", Guid.NewGuid());
        command.Parameters.AddWithValue("@actor", actorUserId);
        command.Parameters.AddWithValue("@customer", customerId);
        command.Parameters.AddWithValue("@action", action);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    private static async Task<CustomerRecord?> ReadCustomerAsync(
        SqlConnection connection,
        SqlTransaction? transaction,
        Guid customerId,
        CancellationToken cancellationToken)
    {
        await using var command = Command(
            connection,
            transaction,
            """
            SELECT customer.CustomerID, customer.BusinessID, customer.CustomerNumber, customer.Name, customer.Phone, customer.NormalizedPhone,
                   customer.SecondaryPhone, customer.SecondaryNormalizedPhone, customer.CustomerClassificationID, customer.PriceTypeID,
                   customer.VariableValueDiscountPercent, customer.IsActive, customer.Notes, customer.RowVersion,
                   classification.Name, priceType.PriceCode, customer.WhatsAppPhoneE164, customer.PhoneVerificationStatus
            FROM dbo.Customers AS customer
            LEFT JOIN dbo.CustomerClassifications AS classification
              ON classification.CustomerClassificationID = customer.CustomerClassificationID
            LEFT JOIN dbo.PriceTypes AS priceType
              ON priceType.PriceTypeID = customer.PriceTypeID
            WHERE customer.CustomerID = @id;
            """);
        command.Parameters.AddWithValue("@id", customerId);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken) ? ReadCustomer(reader) : null;
    }

    private static CustomerRecord ReadCustomer(SqlDataReader reader)
    {
        return new CustomerRecord(
            reader.GetGuid(0),
            reader.GetGuid(1),
            reader.IsDBNull(2) ? null : reader.GetString(2),
            reader.GetString(3),
            reader.IsDBNull(4) ? null : reader.GetString(4),
            reader.IsDBNull(5) ? null : reader.GetString(5),
            reader.IsDBNull(6) ? null : reader.GetString(6),
            reader.IsDBNull(7) ? null : reader.GetString(7),
            reader.IsDBNull(8) ? null : reader.GetGuid(8),
            reader.IsDBNull(9) ? null : reader.GetGuid(9),
            reader.GetDecimal(10),
            reader.GetBoolean(11),
            reader.IsDBNull(12) ? null : reader.GetString(12),
            Convert.ToBase64String((byte[])reader.GetValue(13)),
            reader.FieldCount > 14 && !reader.IsDBNull(14) ? reader.GetString(14) : null,
            reader.FieldCount > 15 && !reader.IsDBNull(15) ? reader.GetString(15) : null,
            reader.FieldCount > 16 && !reader.IsDBNull(16) ? reader.GetString(16) : null,
            reader.FieldCount > 17 && !reader.IsDBNull(17) ? reader.GetString(17) : null);
    }

    private static CustomerClassificationRecord ReadClassification(SqlDataReader reader)
    {
        return new CustomerClassificationRecord(
            reader.GetGuid(0),
            reader.GetGuid(1),
            reader.IsDBNull(2) ? null : reader.GetString(2),
            reader.GetString(3),
            reader.IsDBNull(4) ? null : reader.GetGuid(4),
            reader.GetDecimal(5),
            reader.GetBoolean(6),
            reader.GetBoolean(7));
    }

    private static async Task EnsureCustomerNumberAvailableAsync(
        SqlConnection connection,
        SqlTransaction transaction,
        Guid businessId,
        string? customerNumber,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(customerNumber))
        {
            return;
        }

        await using var command = Command(
            connection,
            transaction,
            "SELECT COUNT(*) FROM dbo.Customers WITH (UPDLOCK, HOLDLOCK) WHERE BusinessID = @business AND CustomerNumber = @number;");
        command.Parameters.AddWithValue("@business", businessId);
        command.Parameters.AddWithValue("@number", customerNumber);
        if ((int)(await command.ExecuteScalarAsync(cancellationToken) ?? 0) > 0)
        {
            throw new CustomerMasterException("رقم الزبون مستخدم بالفعل.");
        }
    }

    private static async Task<string?> LockRegistrationAsync(
        SqlConnection connection,
        SqlTransaction transaction,
        CustomerWriteRequest? request,
        Guid businessId,
        string? customerNumber,
        string? submittedPhone,
        CancellationToken cancellationToken)
    {
        if (!RegistrationVerification.SaveRequiresChallenge(request?.WhatsAppCountryCode))
        {
            return null;
        }

        if (request?.VerificationId is not Guid verificationId || verificationId == Guid.Empty)
        {
            throw new CustomerMasterException("يجب التحقق من رقم الهاتف قبل حفظ الزبون.");
        }

        await using var read = Command(
            connection,
            transaction,
            """
            SELECT DestinationE164, Status, VerifiedAt, CustomerID, BusinessID, CustomerNumber, Provider
            FROM dbo.CustomerPhoneVerificationChallenges WITH (UPDLOCK, ROWLOCK)
            WHERE VerificationID = @id;
            """);
        read.Parameters.AddWithValue("@id", verificationId);
        await using var reader = await read.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken))
        {
            throw new CustomerMasterException("طلب التحقق غير موجود.", StatusCodes.Status404NotFound);
        }

        var destination = reader.GetString(0);
        var status = reader.GetString(1);
        DateTime? verifiedAt = reader.IsDBNull(2) ? null : reader.GetDateTime(2);
        Guid? linked = reader.IsDBNull(3) ? null : reader.GetGuid(3);
        var challengeBusiness = reader.GetGuid(4);
        var challengeNumber = reader.IsDBNull(5) ? null : reader.GetString(5);
        var provider = reader.IsDBNull(6) ? null : reader.GetString(6);
        await reader.CloseAsync();
        if (challengeBusiness != businessId
            || (!string.IsNullOrWhiteSpace(challengeNumber) && !string.Equals(challengeNumber, customerNumber, StringComparison.Ordinal))
            || (provider is not null && !provider.Equals("TwilioVerify", StringComparison.OrdinalIgnoreCase) && !provider.Equals("MetaWhatsApp", StringComparison.OrdinalIgnoreCase)))
        {
            throw new CustomerMasterException("جلسة التحقق غير صالحة أو انتهت.");
        }

        // الرقم الفلسطيني واحد بمقدمتيه 970 و972: التحقق بإحداهما يكفي ولو حُفظ الزبون بالأخرى.
        var samePhone = WhatsAppPhoneForms.For(submittedPhone).E164.Contains(destination, StringComparer.Ordinal);
        var rejection = RegistrationVerification.Rejection(status, linked, destination, samePhone ? destination : submittedPhone, verifiedAt, DateTime.UtcNow);
        if (rejection is not null)
        {
            throw new CustomerMasterException(rejection);
        }

        return destination;
    }

    /// <summary>
    /// تعديل زبون بعد التحقق من رقمه برسالة واتساب منه: الرقم المحقق إن طابق المحفوظ ولم يُستعمل الطلب.
    /// غير ذلك null ويُحفظ التعديل كالمعتاد (التعديل لا يشترط التحقق).
    /// </summary>
    private static async Task<string?> UnusedVerificationAsync(
        SqlConnection connection,
        SqlTransaction transaction,
        CustomerWriteRequest? request,
        Guid businessId,
        string? submittedPhone,
        CancellationToken cancellationToken)
    {
        if (request?.VerificationId is not Guid verificationId || verificationId == Guid.Empty || submittedPhone is null) return null;
        await using var read = Command(
            connection,
            transaction,
            """
            SELECT DestinationE164
            FROM dbo.CustomerPhoneVerificationChallenges WITH (UPDLOCK, ROWLOCK)
            WHERE VerificationID = @id AND BusinessID = @business AND DestinationE164 IN (@phone, @other) AND CustomerID IS NULL
              AND Status = N'Verified' AND VerifiedAt >= DATEADD(MINUTE, -30, SYSUTCDATETIME());
            """);
        // الرقم الفلسطيني واحد بمقدمتيه 970 و972: التحقق بإحداهما يكفي ولو حُفظ الزبون بالأخرى.
        var forms = WhatsAppPhoneForms.For(submittedPhone).E164;
        read.Parameters.AddWithValue("@id", verificationId);
        read.Parameters.AddWithValue("@business", businessId);
        read.Parameters.AddWithValue("@phone", forms[0]);
        read.Parameters.AddWithValue("@other", forms[^1]);
        return await read.ExecuteScalarAsync(cancellationToken) as string;
    }

    private static async Task LinkRegistrationAsync(
        SqlConnection connection,
        SqlTransaction transaction,
        Guid verificationId,
        Guid customerId,
        CancellationToken cancellationToken)
    {
        await using var consume = Command(
            connection,
            transaction,
            """
            UPDATE dbo.CustomerPhoneVerificationChallenges
            SET CustomerID = @customer, ConsumedAt = SYSUTCDATETIME()
            WHERE VerificationID = @id AND CustomerID IS NULL AND Status = N'Verified';
            """);
        consume.Parameters.AddWithValue("@customer", customerId);
        consume.Parameters.AddWithValue("@id", verificationId);
        if (await consume.ExecuteNonQueryAsync(cancellationToken) != 1)
        {
            throw new CustomerMasterException("طلب التحقق مستخدم بالفعل.");
        }
    }

    private static string ConstraintMessage(SqlException exception)
    {
        var text = exception.Message;
        if (text.Contains("FK_Customers_CustomerClassifications", StringComparison.OrdinalIgnoreCase))
        {
            return "نوع الزبون غير صالح.";
        }

        if (text.Contains("FK_Customers_PriceTypes", StringComparison.OrdinalIgnoreCase))
        {
            return "التسعيرة المحددة غير صالحة.";
        }

        if (text.Contains("FK_CustomerPhoneVerificationChallenges_Customer", StringComparison.OrdinalIgnoreCase))
        {
            return "جلسة التحقق غير صالحة أو انتهت.";
        }

        return "بيانات الزبون غير مقبولة.";
    }

    private static void AddCustomer(SqlCommand command, Guid customerId, Guid businessId, CustomerDraft draft)
    {
        command.Parameters.AddWithValue("@id", customerId);
        command.Parameters.AddWithValue("@business", businessId);
        command.Parameters.AddWithValue("@number", (object?)draft.CustomerNumber ?? DBNull.Value);
        command.Parameters.AddWithValue("@name", draft.Name);
        command.Parameters.AddWithValue("@nameStrict", ArabicSearchNormalizer.NormalizeStrict(draft.Name));
        command.Parameters.AddWithValue("@nameLoose", ArabicSearchNormalizer.NormalizeLoose(draft.Name));
        command.Parameters.AddWithValue("@phone", (object?)draft.Phone ?? DBNull.Value);
        command.Parameters.AddWithValue("@normalized", (object?)draft.NormalizedPhone ?? DBNull.Value);
        command.Parameters.AddWithValue("@secondaryPhone", (object?)draft.SecondaryPhone ?? DBNull.Value);
        command.Parameters.AddWithValue("@secondaryNormalized", (object?)draft.SecondaryNormalizedPhone ?? DBNull.Value);
        command.Parameters.AddWithValue("@classification", (object?)draft.ClassificationId ?? DBNull.Value);
        command.Parameters.AddWithValue("@priceType", (object?)draft.PriceTypeId ?? DBNull.Value);
        var discount = command.Parameters.Add("@discount", SqlDbType.Decimal);
        discount.Precision = 7;
        discount.Scale = 4;
        discount.Value = draft.Discount;
        command.Parameters.AddWithValue("@active", draft.IsActive);
        command.Parameters.AddWithValue("@notes", (object?)draft.Notes ?? DBNull.Value);
        command.Parameters.AddWithValue("@whatsApp", (object?)draft.WhatsAppPhoneE164 ?? DBNull.Value);
        command.Parameters.AddWithValue("@consent", draft.WhatsAppConsent);
    }

    private async Task<(string ConnectionString, string Authority, string? SyncState)> CustomerReadTargetAsync(CancellationToken cancellationToken)
    {
        var state = await ReplicaStateAsync(cancellationToken);
        if (state is SharedDataSync.ReplicaReady or SharedDataSync.ReplicaStale)
        {
            var failed = await CentralLastErrorAsync(cancellationToken);
            var syncState = state == SharedDataSync.ReplicaStale || failed is not null
                ? (IsConnectivity(failed) ? SyncOffline : SyncFailed)
                : SyncCurrent;
            if (state == SharedDataSync.ReplicaStale && failed is null)
            {
                syncState = SyncOffline;
            }

            return (connections.CreateBranchConnectionString(), ReplicaAuthority, syncState);
        }

        SqlEndpointSettings? central;
        try
        {
            central = await LinkedCentralAsync(cancellationToken);
        }
        catch (System.Security.Cryptography.CryptographicException)
        {
            throw new CustomerMasterException("تعذر قراءة اتصال القاعدة المركزية.", StatusCodes.Status503ServiceUnavailable);
        }

        if (central is null)
        {
            if (state == SharedDataSync.ReplicaBootstrapping)
            {
                throw new CustomerMasterException("جارٍ التحضير. نسخة الزبائن المحلية غير مكتملة.", StatusCodes.Status503ServiceUnavailable);
            }

            return (connections.CreateBranchConnectionString(), BranchAuthority, null);
        }

        return (central.BuildConnectionString(central.DatabaseName), CentralAuthority, state == SharedDataSync.ReplicaBootstrapping ? SyncPreparing : null);
    }

    private async Task<string> ReplicaStateAsync(CancellationToken cancellationToken)
    {
        await using var connection = new SqlConnection(connections.CreateBranchConnectionString());
        await connection.OpenAsync(cancellationToken);
        await using var command = new SqlCommand(
            "SELECT SettingValue FROM dbo.SystemSettings WHERE SettingKey = @key;",
            connection);
        command.Parameters.AddWithValue("@key", SharedDataSync.ReplicaStateKey);
        return await command.ExecuteScalarAsync(cancellationToken) as string ?? SharedDataSync.ReplicaNotInitialized;
    }

    private async Task<string?> CentralLastErrorAsync(CancellationToken cancellationToken)
    {
        await using var connection = new SqlConnection(connections.CreateBranchConnectionString());
        await connection.OpenAsync(cancellationToken);
        await using var command = new SqlCommand(
            "SELECT LastError FROM dbo.SyncEndpoints WHERE DatabaseRole = N'Central';",
            connection);
        return await command.ExecuteScalarAsync(cancellationToken) as string;
    }

    private static CustomerMasterException ReplicaUnavailable(string? syncState, Exception _)
    {
        var message = syncState == SyncPreparing
            ? "جارٍ التحضير. نسخة الزبائن المحلية غير مكتملة."
            : "تعذر الوصول إلى الزبائن. النسخة المحلية غير مهيأة.";
        return new CustomerMasterException(message, StatusCodes.Status503ServiceUnavailable);
    }

    private static bool IsConnectivity(string? error)
    {
        if (string.IsNullOrWhiteSpace(error))
        {
            return false;
        }

        return error.Contains("network", StringComparison.OrdinalIgnoreCase)
            || error.Contains("timeout", StringComparison.OrdinalIgnoreCase)
            || error.Contains("unreachable", StringComparison.OrdinalIgnoreCase)
            || error.Contains("تعذر الوصول", StringComparison.Ordinal)
            || error.Contains("غير متاحة", StringComparison.Ordinal);
    }

    private async Task<SqlEndpointSettings?> LinkedCentralAsync(CancellationToken cancellationToken)
    {
        await using var connection = new SqlConnection(connections.CreateBranchConnectionString());
        await connection.OpenAsync(cancellationToken);
        await using var syncTable = new SqlCommand("SELECT OBJECT_ID(N'dbo.SyncEndpoints', N'U');", connection);
        if (await syncTable.ExecuteScalarAsync(cancellationToken) is null or DBNull)
        {
            return null;
        }

        await using var roleCommand = new SqlCommand(
            "SELECT SettingValue FROM dbo.SystemSettings WHERE SettingKey = N'DatabaseRole';",
            connection);
        var role = await roleCommand.ExecuteScalarAsync(cancellationToken) as string;
        if (string.Equals(role, DatabaseRole.Central, StringComparison.Ordinal))
        {
            return null;
        }

        var endpoint = await endpoints.GetAsync(DatabaseRole.Central, cancellationToken);
        var settings = await endpoints.ReadSettingsAsync(DatabaseRole.Central, cancellationToken);
        if (settings is null || !string.Equals(settings.DatabaseRole, DatabaseRole.Central, StringComparison.Ordinal))
        {
            return null;
        }

        if (endpoint is null || !string.Equals(endpoint.Status, SqlEndpointSettings.Linked, StringComparison.Ordinal))
        {
            if (string.IsNullOrWhiteSpace(settings.Password))
            {
                return null;
            }
        }

        return settings;
    }

    private static SqlCommand Command(SqlConnection connection, SqlTransaction? transaction, string sql)
    {
        return new SqlCommand(sql, connection, transaction);
    }

    private static string Required(string? value, string message, int maxLength)
    {
        var trimmed = value?.Trim() ?? "";
        if (trimmed.Length == 0)
        {
            throw new CustomerMasterException(message);
        }

        if (trimmed.Length > maxLength)
        {
            throw new CustomerMasterException(message);
        }

        return trimmed;
    }

    private static string? Optional(string? value, int maxLength)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        var trimmed = value.Trim();
        if (trimmed.Length > maxLength)
        {
            throw new CustomerMasterException("أحد الحقول أطول من الحد المسموح.");
        }

        return trimmed;
    }

    private static string Like(string value)
    {
        return "%" + value.Replace("[", "[[]", StringComparison.Ordinal).Replace("%", "[%]", StringComparison.Ordinal).Replace("_", "[_]", StringComparison.Ordinal) + "%";
    }

    private static CustomerMasterException UniqueMessage(SqlException exception)
    {
        if (exception.Message.Contains("CustomerNumber", StringComparison.OrdinalIgnoreCase))
        {
            return new CustomerMasterException("رقم الزبون مستخدم بالفعل.");
        }

        return new CustomerMasterException("تعذر حفظ الزبون لأن بياناته تتعارض مع سجل موجود.");
    }

    private sealed record CustomerDraft(
        string? CustomerNumber,
        string Name,
        string? Phone,
        string? NormalizedPhone,
        string? SecondaryPhone,
        string? SecondaryNormalizedPhone,
        Guid? ClassificationId,
        Guid? PriceTypeId,
        decimal Discount,
        bool IsActive,
        string? Notes,
        byte[] RowVersion,
        string? WhatsAppPhoneE164,
        bool WhatsAppConsent);
}

public sealed record OfflineSpecialPrice(Guid CustomerItemSpecialPriceId, Guid ItemId, decimal SpecialPrice, decimal MinimumQuantity, decimal BundlePrice);

public sealed record OfflineCustomer(
    Guid CustomerId,
    string? CustomerNumber,
    string Name,
    string NameStrict,
    string NameLoose,
    string? Phone,
    string? NormalizedPhone,
    string? SecondaryNormalizedPhone,
    Guid? CustomerClassificationId,
    string? ClassificationName,
    Guid? PriceTypeId,
    string? PriceCode,
    decimal? VariableValueDiscountPercent,
    bool IsActive,
    string? Notes,
    string? WhatsAppPhoneE164,
    string? PhoneVerificationStatus,
    IReadOnlyList<OfflineSpecialPrice> SpecialPrices);

/// <summary>Next: معرّف آخر زبون لطلب الصفحة التالية، أو null إن انتهت.</summary>
public sealed record OfflineCustomerPage(IReadOnlyList<OfflineCustomer> Customers, Guid? Next, Guid BusinessId)
{
    public const int MaxTake = 1000;

    /// <summary>هل قد يُطلب التحقق من زبون (قواعد «توجيه التحقق» فعالة).</summary>
    public bool MayRequireVerification { get; init; }
}
