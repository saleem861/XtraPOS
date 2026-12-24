using System.Data;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Identity;
using Microsoft.Data.SqlClient;
using XtraPOS.Api.Data;
using XtraPOS.Api.Security;
using XtraPOS.Api.Subscriptions;

namespace XtraPOS.Api.Platform;

public sealed record VendorLicense(
    Guid LicenseId,
    string CompanyName,
    string Kind,
    string Status,
    string CodeHint,
    int MaxBranches,
    int MaxDevices,
    int UsedBranches,
    int UsedDevices,
    DateOnly? ExpiresAt,
    string? Note,
    string? CentralServer,
    int? CentralPort,
    string? CentralDatabase,
    DateTime CreatedAt,
    DateTime? ActivatedAt);

public sealed record VendorDevice(
    Guid DeviceId,
    string Kind,
    string Name,
    int? PosNumber,
    string? BranchName,
    bool IsActive,
    DateTime RegisteredAt,
    DateTime? LastSeenAt,
    string? LastSeenIp,
    bool FingerprintBound,
    DateTime? DuplicateFlaggedAt,
    string SlotState = LicenseSlots.Used);

public sealed record VendorEvent(long EventId, DateTime OccurredAt, Guid? LicenseId, string? CompanyName, string EventType, string? Detail, string? Address);

public sealed record NewLicenseInput(
    string? CompanyName,
    string? Kind,
    int MaxBranches,
    int MaxDevices,
    DateOnly? ExpiresAt,
    string? Note,
    string? CentralServer,
    int? CentralPort,
    string? CentralDatabase,
    string? CentralUser,
    string? CentralPassword);

public sealed record CentralTestResult(bool Ok, bool DatabaseExists, bool IsCentral, bool CanCreate, string Message);

/// <summary>حساب البائع وتراخيصه وسجل الأحداث (المسار 1).</summary>
public sealed class VendorService(PlatformDatabase platform, PasswordService passwords, IDataProtectionProvider protection)
{
    public const string Scheme = "XtraPOS.Vendor";
    public const string VendorClaim = "xtrapos:vendor";
    internal const string CentralPasswordPurpose = "XtraPOS.Platform.CentralPassword.v1";

    private IDataProtector Protector => protection.CreateProtector(CentralPasswordPurpose);

    // ------------------------------------------------------------------
    // حساب البائع
    // ------------------------------------------------------------------

    /// <summary>ينشئ حساب البائع أو يغيّر كلمة مروره (أمر على السيرفر لمرة واحدة).</summary>
    public async Task<bool> SetVendorUserAsync(string username, string password, CancellationToken cancellationToken)
    {
        var name = username.Trim();
        if (name.Length is 0 or > 100) throw new PlatformException("اسم المستخدم غير صالح.");
        if (password.Length < 12) throw new PlatformException("كلمة المرور يجب أن تكون 12 حرفاً على الأقل.");
        await using var connection = await platform.OpenAsync(cancellationToken);
        var id = Guid.NewGuid();
        var hash = passwords.Hash(new AppUser { UserId = id, Username = name }, password);
        await using var command = new SqlCommand(
            """
            MERGE dbo.VendorUsers WITH (HOLDLOCK) AS target
            USING (SELECT @normalized AS NormalizedUsername) AS source ON target.NormalizedUsername = source.NormalizedUsername
            WHEN MATCHED THEN UPDATE SET PasswordHash = @hash, IsActive = 1, SessionVersion = target.SessionVersion + 1
            WHEN NOT MATCHED THEN INSERT (VendorUserID, Username, NormalizedUsername, PasswordHash) VALUES (@id, @name, @normalized, @hash)
            OUTPUT $action;
            """,
            connection);
        command.Parameters.Add("@id", SqlDbType.UniqueIdentifier).Value = id;
        command.Parameters.Add("@name", SqlDbType.NVarChar, 100).Value = name;
        command.Parameters.Add("@normalized", SqlDbType.NVarChar, 100).Value = name.ToUpperInvariant();
        command.Parameters.Add("@hash", SqlDbType.NVarChar, 500).Value = hash;
        var action = (string?)await command.ExecuteScalarAsync(cancellationToken);
        return action == "INSERT";
    }

    public async Task<Guid?> VerifyVendorAsync(string? username, string? password, string? address, CancellationToken cancellationToken)
    {
        var name = (username ?? "").Trim();
        if (name.Length is 0 or > 100 || string.IsNullOrEmpty(password)) return null;
        await using var connection = await platform.OpenAsync(cancellationToken);
        Guid id;
        string hash;
        await using (var read = new SqlCommand(
            "SELECT VendorUserID, PasswordHash FROM dbo.VendorUsers WHERE NormalizedUsername = @name AND IsActive = 1;",
            connection))
        {
            read.Parameters.Add("@name", SqlDbType.NVarChar, 100).Value = name.ToUpperInvariant();
            await using var reader = await read.ExecuteReaderAsync(cancellationToken);
            if (!await reader.ReadAsync(cancellationToken))
            {
                await reader.DisposeAsync();
                await LogAsync(connection, null, null, "VendorLoginFailed", name, address, cancellationToken);
                return null;
            }

            id = reader.GetGuid(0);
            hash = reader.GetString(1);
        }

        if (passwords.Verify(new AppUser { UserId = id, Username = name }, hash, password) == PasswordVerificationResult.Failed)
        {
            await LogAsync(connection, null, null, "VendorLoginFailed", name, address, cancellationToken);
            return null;
        }

        await using (var touch = new SqlCommand("UPDATE dbo.VendorUsers SET LastLoginAt = SYSUTCDATETIME() WHERE VendorUserID = @id;", connection))
        {
            touch.Parameters.Add("@id", SqlDbType.UniqueIdentifier).Value = id;
            await touch.ExecuteNonQueryAsync(cancellationToken);
        }

        await LogAsync(connection, null, null, "VendorLogin", name, address, cancellationToken);
        return id;
    }

    // ------------------------------------------------------------------
    // التراخيص
    // ------------------------------------------------------------------

    public async Task<IReadOnlyList<VendorLicense>> LicensesAsync(CancellationToken cancellationToken)
    {
        await using var connection = await platform.OpenAsync(cancellationToken);
        await using var command = new SqlCommand(
            $"""
            SELECT license.LicenseID, license.CompanyName, license.Kind, license.CodeHint, license.MaxBranches, license.MaxDevices,
                   (SELECT COUNT(*) FROM dbo.CompanyBranches AS branch WHERE branch.CompanyID = company.CompanyID),
                   (SELECT COUNT(*) FROM dbo.CompanyDevices WHERE CompanyID = company.CompanyID AND {LicenseSlots.CountedSql}),
                   license.ExpiresAt, license.Note, license.CentralServer, license.CentralPort, license.CentralDatabase,
                   license.CreatedAt, license.ActivatedAt, license.SuspendedAt
            FROM dbo.Licenses AS license
            LEFT JOIN dbo.Companies AS company ON company.LicenseID = license.LicenseID
            ORDER BY license.CreatedAt DESC;
            """,
            connection);
        var today = DateOnly.FromDateTime(DateTime.UtcNow);
        var rows = new List<VendorLicense>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            DateOnly? expires = reader.IsDBNull(8) ? null : DateOnly.FromDateTime(reader.GetDateTime(8));
            DateTime? activated = reader.IsDBNull(14) ? null : Utc(reader.GetDateTime(14));
            DateTime? suspended = reader.IsDBNull(15) ? null : Utc(reader.GetDateTime(15));
            rows.Add(new VendorLicense(
                reader.GetGuid(0),
                reader.GetString(1),
                reader.GetString(2),
                PlatformRules.StatusOf(activated, suspended, expires, today),
                reader.GetString(3),
                reader.GetInt32(4),
                reader.GetInt32(5),
                reader.GetInt32(6),
                reader.GetInt32(7),
                expires,
                reader.IsDBNull(9) ? null : reader.GetString(9),
                reader.IsDBNull(10) ? null : reader.GetString(10),
                reader.IsDBNull(11) ? null : reader.GetInt32(11),
                reader.IsDBNull(12) ? null : reader.GetString(12),
                Utc(reader.GetDateTime(13)),
                activated));
        }

        return rows;
    }

    /// <summary>يصدر ترخيصاً ويرجع رمزه مرة واحدة (يُحفظ مُجزّأً فقط).</summary>
    public async Task<(Guid LicenseId, string Code)> IssueAsync(Guid vendorUserId, NewLicenseInput input, string? address, CancellationToken cancellationToken)
    {
        var company = (input.CompanyName ?? "").Trim();
        var kind = PlatformRules.NormalizeKind(input.Kind) ?? throw new PlatformException("نوع الترخيص غير صالح.");
        if (company.Length is 0 or > 200) throw new PlatformException("يرجى إدخال اسم الشركة.");
        if (!PlatformRules.IsValidLimit(input.MaxBranches) || !PlatformRules.IsValidLimit(input.MaxDevices))
        {
            throw new PlatformException("حدود الفروع والأجهزة يجب أن تكون أرقاماً موجبة.");
        }

        if (input.ExpiresAt is DateOnly expires && expires < DateOnly.FromDateTime(DateTime.UtcNow))
        {
            throw new PlatformException("تاريخ الانتهاء في الماضي.");
        }

        string? protectedPassword = null;
        if (kind == PlatformRules.KindCentral)
        {
            ValidateCentral(input.CentralServer, input.CentralPort, input.CentralDatabase, input.CentralUser, input.CentralPassword);
            protectedPassword = Protector.Protect(input.CentralPassword!);
        }

        var code = PlatformRules.NewLicenseCode();
        var id = Guid.NewGuid();
        await using var connection = await platform.OpenAsync(cancellationToken);
        await InsertLicenseAsync(connection, null, id, code, null, input with { CompanyName = company, Kind = kind }, protectedPassword, vendorUserId, cancellationToken);
        await LogAsync(connection, id, null, "LicenseIssued", $"{company} — {kind}, {input.MaxBranches} فروع، {input.MaxDevices} أجهزة", address, cancellationToken);
        return (id, code);
    }

    /// <summary>
    /// سطر الترخيص نفسه، من صفحة البائع أو من بوابة الاشتراك بعد دفع مؤكد (داخل معاملتها، وبرمز له مدة).
    /// المدخلات مُتحقَّق منها عند المتصل.
    /// </summary>
    internal static async Task InsertLicenseAsync(
        SqlConnection connection,
        SqlTransaction? transaction,
        Guid id,
        string code,
        DateTime? codeExpiresAt,
        NewLicenseInput input,
        string? protectedPassword,
        Guid createdBy,
        CancellationToken cancellationToken)
    {
        await using var insert = new SqlCommand(
            """
            INSERT INTO dbo.Licenses
                (LicenseID, CodeHash, CodeHint, CompanyName, Kind, MaxBranches, MaxDevices, ExpiresAt, Note,
                 CentralServer, CentralPort, CentralDatabase, CentralUser, CentralPasswordProtected, CreatedByVendorUserID, CodeExpiresAt)
            VALUES
                (@id, @hash, @hint, @company, @kind, @branches, @devices, @expires, @note,
                 @server, @port, @database, @user, @password, @vendor, @codeExpires);
            """,
            connection,
            transaction);
        insert.Parameters.Add("@id", SqlDbType.UniqueIdentifier).Value = id;
        insert.Parameters.Add("@hash", SqlDbType.VarBinary, 32).Value = PlatformRules.HashCode(code);
        insert.Parameters.Add("@hint", SqlDbType.NVarChar, 8).Value = PlatformRules.Hint(code);
        insert.Parameters.Add("@company", SqlDbType.NVarChar, 200).Value = input.CompanyName!.Trim();
        insert.Parameters.Add("@kind", SqlDbType.NVarChar, 20).Value = input.Kind;
        insert.Parameters.Add("@branches", SqlDbType.Int).Value = input.MaxBranches;
        insert.Parameters.Add("@devices", SqlDbType.Int).Value = input.MaxDevices;
        insert.Parameters.Add("@expires", SqlDbType.Date).Value = (object?)input.ExpiresAt?.ToDateTime(TimeOnly.MinValue) ?? DBNull.Value;
        insert.Parameters.Add("@note", SqlDbType.NVarChar, 500).Value = (object?)Trimmed(input.Note, 500) ?? DBNull.Value;
        var central = input.Kind == PlatformRules.KindCentral;
        insert.Parameters.Add("@server", SqlDbType.NVarChar, 200).Value = central ? input.CentralServer!.Trim() : DBNull.Value;
        insert.Parameters.Add("@port", SqlDbType.Int).Value = central && input.CentralPort is int port ? port : DBNull.Value;
        insert.Parameters.Add("@database", SqlDbType.NVarChar, 128).Value = central ? input.CentralDatabase!.Trim() : DBNull.Value;
        insert.Parameters.Add("@user", SqlDbType.NVarChar, 128).Value = central ? input.CentralUser!.Trim() : DBNull.Value;
        insert.Parameters.Add("@password", SqlDbType.NVarChar).Value = (object?)protectedPassword ?? DBNull.Value;
        insert.Parameters.Add("@vendor", SqlDbType.UniqueIdentifier).Value = createdBy;
        insert.Parameters.Add("@codeExpires", SqlDbType.DateTime2).Value = (object?)codeExpiresAt ?? DBNull.Value;
        await insert.ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task UpdateAsync(Guid licenseId, int maxBranches, int maxDevices, DateOnly? expiresAt, string? note, string? address, CancellationToken cancellationToken, Actor? actor = null, string? reason = null)
    {
        if (!PlatformRules.IsValidLimit(maxBranches) || !PlatformRules.IsValidLimit(maxDevices))
        {
            throw new PlatformException("حدود الفروع والأجهزة يجب أن تكون أرقاماً موجبة.");
        }

        var before = (await LicensesAsync(cancellationToken)).FirstOrDefault(item => item.LicenseId == licenseId);
        await using var connection = await platform.OpenAsync(cancellationToken);
        await using var command = new SqlCommand(
            """
            UPDATE dbo.Licenses
            SET MaxBranches = @branches, MaxDevices = @devices, ExpiresAt = @expires, Note = @note, UpdatedAt = SYSUTCDATETIME()
            WHERE LicenseID = @id;
            """,
            connection);
        command.Parameters.Add("@id", SqlDbType.UniqueIdentifier).Value = licenseId;
        command.Parameters.Add("@branches", SqlDbType.Int).Value = maxBranches;
        command.Parameters.Add("@devices", SqlDbType.Int).Value = maxDevices;
        command.Parameters.Add("@expires", SqlDbType.Date).Value = (object?)expiresAt?.ToDateTime(TimeOnly.MinValue) ?? DBNull.Value;
        command.Parameters.Add("@note", SqlDbType.NVarChar, 500).Value = (object?)Trimmed(note, 500) ?? DBNull.Value;
        if (await command.ExecuteNonQueryAsync(cancellationToken) == 0) throw new PlatformException("الترخيص غير موجود.", StatusCodes.Status404NotFound);
        await LogAsync(connection, licenseId, null, "LicenseUpdated", $"{maxBranches} فروع، {maxDevices} أجهزة، الانتهاء {(expiresAt?.ToString("yyyy-MM-dd") ?? "بلا انتهاء")}", address, cancellationToken);
        await AuditAsync(connection, actor, "LicenseUpdated", licenseId, reason,
            new { before!.MaxBranches, before.MaxDevices, before.ExpiresAt, before.Note }, new { MaxBranches = maxBranches, MaxDevices = maxDevices, ExpiresAt = expiresAt, Note = note }, cancellationToken);
    }

    /// <summary>التعديل اليدوي على ترخيص: من ومتى ولماذا، والقيم قبل وبعد.</summary>
    private static Task AuditAsync(SqlConnection connection, Actor? actor, string action, Guid licenseId, string? reason, object before, object after, CancellationToken cancellationToken) =>
        actor is null ? Task.CompletedTask : AdminLog.WriteAsync(connection, null, actor, action, licenseId.ToString(), reason, before, after, cancellationToken);

    public async Task SetSuspendedAsync(Guid licenseId, bool suspended, string? address, CancellationToken cancellationToken, Actor? actor = null, string? reason = null)
    {
        await using var connection = await platform.OpenAsync(cancellationToken);
        await using var command = new SqlCommand(
            suspended
                ? "UPDATE dbo.Licenses SET SuspendedAt = SYSUTCDATETIME(), UpdatedAt = SYSUTCDATETIME() WHERE LicenseID = @id AND SuspendedAt IS NULL;"
                : "UPDATE dbo.Licenses SET SuspendedAt = NULL, UpdatedAt = SYSUTCDATETIME() WHERE LicenseID = @id AND SuspendedAt IS NOT NULL;",
            connection);
        command.Parameters.Add("@id", SqlDbType.UniqueIdentifier).Value = licenseId;
        if (await command.ExecuteNonQueryAsync(cancellationToken) == 0)
        {
            throw new PlatformException(suspended ? "الترخيص موقوف أصلاً أو غير موجود." : "الترخيص غير موقوف.", StatusCodes.Status409Conflict);
        }

        await LogAsync(connection, licenseId, null, suspended ? "LicenseSuspended" : "LicenseResumed", null, address, cancellationToken);
        await AuditAsync(connection, actor, suspended ? "LicenseSuspended" : "LicenseResumed", licenseId, reason, new { suspended = !suspended }, new { suspended }, cancellationToken);
    }

    public async Task<IReadOnlyList<VendorEvent>> EventsAsync(int take, CancellationToken cancellationToken)
    {
        await using var connection = await platform.OpenAsync(cancellationToken);
        await using var command = new SqlCommand(
            """
            SELECT TOP (@take) event.EventID, event.OccurredAt, COALESCE(event.LicenseID, company.LicenseID),
                   COALESCE(license.CompanyName, company.Name), event.EventType, event.Detail, event.Address
            FROM dbo.LicenseEvents AS event
            LEFT JOIN dbo.Licenses AS license ON license.LicenseID = event.LicenseID
            LEFT JOIN dbo.Companies AS company ON company.CompanyID = event.CompanyID
            ORDER BY event.EventID DESC;
            """,
            connection);
        command.Parameters.Add("@take", SqlDbType.Int).Value = Math.Clamp(take, 1, 500);
        var rows = new List<VendorEvent>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            rows.Add(new VendorEvent(
                reader.GetInt64(0),
                Utc(reader.GetDateTime(1)),
                reader.IsDBNull(2) ? null : reader.GetGuid(2),
                reader.IsDBNull(3) ? null : reader.GetString(3),
                reader.GetString(4),
                reader.IsDBNull(5) ? null : reader.GetString(5),
                reader.IsDBNull(6) ? null : reader.GetString(6)));
        }

        return rows;
    }

    /// <summary>
    /// أجهزة شركة الترخيص كما يعرفها الموقع: للتأكد قبل تفعيل الحالة الموقّعة أن كل نقطة حية مسجّلة وتتصل،
    /// ولرؤية الأجهزة المكررة. البصمة نفسها لا تُعرض، فقط هل رُبطت.
    /// </summary>
    public async Task<Guid?> CompanyIdAsync(Guid licenseId, CancellationToken cancellationToken)
    {
        await using var connection = await platform.OpenAsync(cancellationToken);
        await using var command = new SqlCommand("SELECT CompanyID FROM dbo.Companies WHERE LicenseID = @license;", connection);
        command.Parameters.Add("@license", SqlDbType.UniqueIdentifier).Value = licenseId;
        return await command.ExecuteScalarAsync(cancellationToken) as Guid?;
    }

    public async Task<IReadOnlyList<VendorDevice>> DevicesAsync(Guid licenseId, CancellationToken cancellationToken)
    {
        await using var connection = await platform.OpenAsync(cancellationToken);
        await using var command = new SqlCommand(
            """
            SELECT device.DeviceID, device.Kind, device.Name, device.PosNumber, branch.Name, device.IsActive,
                   device.RegisteredAt, device.LastSeenAt, device.LastSeenIp,
                   CASE WHEN device.FingerprintHash IS NULL THEN 0 ELSE 1 END, device.DuplicateFlaggedAt, device.SlotState
            FROM dbo.CompanyDevices AS device
            JOIN dbo.Companies AS company ON company.CompanyID = device.CompanyID
            LEFT JOIN dbo.CompanyBranches AS branch ON branch.CompanyID = device.CompanyID AND branch.BranchID = device.BranchID
            WHERE company.LicenseID = @license
            ORDER BY device.Kind, branch.Name, device.PosNumber;
            """,
            connection);
        command.Parameters.Add("@license", SqlDbType.UniqueIdentifier).Value = licenseId;
        var rows = new List<VendorDevice>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            rows.Add(new VendorDevice(
                reader.GetGuid(0),
                reader.GetString(1),
                reader.GetString(2),
                reader.IsDBNull(3) ? null : reader.GetInt32(3),
                reader.IsDBNull(4) ? null : reader.GetString(4),
                reader.GetBoolean(5),
                Utc(reader.GetDateTime(6)),
                reader.IsDBNull(7) ? null : Utc(reader.GetDateTime(7)),
                reader.IsDBNull(8) ? null : reader.GetString(8),
                reader.GetInt32(9) == 1,
                reader.IsDBNull(10) ? null : Utc(reader.GetDateTime(10)),
                reader.GetString(11)));
        }

        return rows;
    }

    /// <summary>
    /// «اختبار الاتصال» لقاعدة المركز في ترخيص مركزي: الخادم يُفتح، والقاعدة موجودة (مركز؟) أو الحساب يستطيع إنشاءها.
    /// لا يُنشئ شيئاً.
    /// </summary>
    public static async Task<CentralTestResult> TestCentralAsync(string? server, int? port, string? database, string? user, string? password, CancellationToken cancellationToken)
    {
        ValidateCentral(server, port, database, user, password);
        var databaseName = database!.Trim();
        var builder = new SqlConnectionStringBuilder
        {
            DataSource = port is int value ? $"{server!.Trim()},{value}" : server!.Trim(),
            InitialCatalog = "master",
            UserID = user!.Trim(),
            Password = password,
            Encrypt = true,
            TrustServerCertificate = true,
            ConnectTimeout = 15,
            ApplicationName = "XtraPOS Platform",
        };
        try
        {
            await using var connection = new SqlConnection(builder.ConnectionString);
            await connection.OpenAsync(cancellationToken);
            await using var command = new SqlCommand(
                """
                SELECT CASE WHEN DB_ID(@name) IS NULL THEN 0 ELSE 1 END,
                       CASE WHEN IS_SRVROLEMEMBER('sysadmin') = 1 OR IS_SRVROLEMEMBER('dbcreator') = 1
                                 OR HAS_PERMS_BY_NAME(NULL, NULL, 'CREATE ANY DATABASE') = 1 THEN 1 ELSE 0 END;
                """,
                connection);
            command.Parameters.Add("@name", SqlDbType.NVarChar, 128).Value = databaseName;
            bool exists, canCreate;
            await using (var reader = await command.ExecuteReaderAsync(cancellationToken))
            {
                await reader.ReadAsync(cancellationToken);
                exists = reader.GetInt32(0) == 1;
                canCreate = reader.GetInt32(1) == 1;
            }

            var isCentral = false;
            if (exists)
            {
                connection.ChangeDatabase(databaseName);
                await using var role = new SqlCommand(
                    """
                    SELECT CASE WHEN OBJECT_ID(N'dbo.SystemSettings', N'U') IS NOT NULL
                                 AND EXISTS (SELECT 1 FROM dbo.SystemSettings WHERE SettingKey = N'DatabaseRole' AND SettingValue = N'Central')
                           THEN 1 ELSE 0 END;
                    """,
                    connection);
                isCentral = Convert.ToInt32(await role.ExecuteScalarAsync(cancellationToken)) == 1;
            }

            var message = exists
                ? isCentral
                    ? "الاتصال ناجح. القاعدة موجودة وهي قاعدة مركز، وستُستعمل كما هي."
                    : "الاتصال ناجح، لكن قاعدة بهذا الاسم موجودة وليست قاعدة مركز. اختر اسماً آخر."
                : canCreate
                    ? "الاتصال ناجح. القاعدة غير موجودة، وستُنشأ عند أول استعمال للترخيص."
                    : "الاتصال ناجح، لكن هذا الحساب لا يملك صلاحية إنشاء قاعدة.";
            return new CentralTestResult(exists ? isCentral : canCreate, exists, isCentral, canCreate, message);
        }
        catch (SqlException exception)
        {
            return new CentralTestResult(false, false, false, false, "تعذر الاتصال: " + Sync.SqlEndpointSettings.DescribeConnectionFailure(exception));
        }
    }

    private static void ValidateCentral(string? server, int? port, string? database, string? user, string? password)
    {
        if (string.IsNullOrWhiteSpace(server) || server.Trim().Length > 200) throw new PlatformException("يرجى إدخال عنوان خادم قاعدة المركز.");
        if (port is <= 0 or > 65535) throw new PlatformException("المنفذ غير صالح.");
        if (!PlatformRules.IsSafeDatabaseName(database?.Trim())) throw new PlatformException("اسم قاعدة المركز غير صالح (حروف إنجليزية وأرقام و _).");
        if (string.IsNullOrWhiteSpace(user) || string.IsNullOrEmpty(password)) throw new PlatformException("يرجى إدخال حساب قاعدة المركز وكلمة مروره.");
    }

    public static async Task LogAsync(SqlConnection connection, Guid? licenseId, Guid? companyId, string type, string? detail, string? address, CancellationToken cancellationToken)
    {
        await using var command = new SqlCommand(
            "INSERT INTO dbo.LicenseEvents (LicenseID, CompanyID, EventType, Detail, Address) VALUES (@license, @company, @type, @detail, @address);",
            connection);
        command.Parameters.Add("@license", SqlDbType.UniqueIdentifier).Value = (object?)licenseId ?? DBNull.Value;
        command.Parameters.Add("@company", SqlDbType.UniqueIdentifier).Value = (object?)companyId ?? DBNull.Value;
        command.Parameters.Add("@type", SqlDbType.NVarChar, 40).Value = type;
        command.Parameters.Add("@detail", SqlDbType.NVarChar, 500).Value = (object?)Trimmed(detail, 500) ?? DBNull.Value;
        command.Parameters.Add("@address", SqlDbType.NVarChar, 64).Value = (object?)Trimmed(address, 64) ?? DBNull.Value;
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    private static string? Trimmed(string? value, int max)
    {
        var text = value?.Trim();
        return string.IsNullOrEmpty(text) ? null : text.Length > max ? text[..max] : text;
    }

    private static DateTime Utc(DateTime value) => DateTime.SpecifyKind(value, DateTimeKind.Utc);
}
