using System.Data;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Data.SqlClient;

namespace XtraPOS.Api.Platform;

public sealed record LicenseCodeRequest(string? Code);

public sealed record LicensePreview(
    string CompanyName,
    string Kind,
    string Status,
    int MaxBranches,
    int MaxDevices,
    DateOnly? ExpiresAt,
    string? CentralDatabase,
    bool Activated);

public sealed record ActivationBranch(Guid BranchId, string? Name);

public sealed record ActivationDevice(Guid DeviceId, Guid BranchId, string? Kind, int? PosNumber, string? Name);

public sealed record ActivationRequest(
    string? Code,
    Guid BusinessId,
    string? BusinessName,
    string? CentralServer,
    int? CentralPort,
    string? CentralDatabase,
    Guid DeviceId,
    IReadOnlyList<ActivationBranch>? Branches,
    IReadOnlyList<ActivationDevice>? Devices,
    string? Fingerprint = null);

/// <summary>مفتاح الشركة، ومعه (من الخطوة ج) معرّف هذا الحاسوب وبصمته ليوقّع الموقع حالته.</summary>
public sealed record CompanyAuthRequest(Guid CompanyId, string? CompanyKey, Guid? DeviceId = null, string? Fingerprint = null);

public sealed record CompanyLicenseView(
    Guid CompanyId,
    string CompanyName,
    string Kind,
    string Status,
    int MaxBranches,
    int MaxDevices,
    int UsedBranches,
    int UsedDevices,
    DateOnly? ExpiresAt,
    DateTime? ActivatedAt,
    string? JoinCode,
    SignedLicenseStatus? Signed = null);

public sealed record ActivationResult(CompanyLicenseView Company, string CompanyKey);

public sealed record DeviceStatusRequest(Guid DeviceId, string? Fingerprint, Guid? BusinessId = null);

public sealed record DeviceLicenseView(Guid CompanyId, string CompanyName, string Status, DateOnly? ExpiresAt, SignedLicenseStatus? Signed);

/// <summary>ما يحتاجه إعداد شركة جديدة من ترخيصها. كلمة مرور المركز تبقى على الموقع ولا تظهر في المتصفح.</summary>
public sealed record SetupLicense(
    string CompanyName,
    string Kind,
    string? CentralServer,
    int? CentralPort,
    string? CentralDatabase,
    string? CentralUser,
    string? CentralPassword);

/// <summary>
/// المسار 2 على الموقع: معاينة رمز الترخيص، وتفعيله لشركة قائمة (فروعها وأجهزتها من مركزها)،
/// وحالة الشركة ورمز انضمامها لحاسوبها (بمفتاح الشركة).
/// </summary>
public sealed class LicenseService(PlatformDatabase platform, IDataProtectionProvider protection, LicenseSigner signer)
{
    private const string JoinCodePurpose = "XtraPOS.Platform.JoinCode.v1";
    private const int MaxListed = 10000;

    private IDataProtector JoinProtector => protection.CreateProtector(JoinCodePurpose);

    public async Task<LicensePreview> PreviewAsync(string? code, string? address, CancellationToken cancellationToken)
    {
        var normalized = PlatformRules.NormalizeLicenseCode(code) ?? throw Rejected();
        await using var connection = await platform.OpenAsync(cancellationToken);
        await using var command = new SqlCommand(
            $"""
            SELECT LicenseID, CompanyName, Kind, MaxBranches, MaxDevices, ExpiresAt, CentralDatabase, ActivatedAt, SuspendedAt
            FROM dbo.Licenses WHERE CodeHash = @hash AND {PlatformRules.UsableCodeSql};
            """,
            connection);
        command.Parameters.Add("@hash", SqlDbType.VarBinary, 32).Value = PlatformRules.HashCode(normalized);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken))
        {
            await reader.DisposeAsync();
            await VendorService.LogAsync(connection, null, null, "LicenseCodeRejected", PlatformRules.Hint(normalized), address, cancellationToken);
            throw Rejected();
        }

        DateOnly? expires = reader.IsDBNull(5) ? null : DateOnly.FromDateTime(reader.GetDateTime(5));
        DateTime? activated = reader.IsDBNull(7) ? null : reader.GetDateTime(7);
        DateTime? suspended = reader.IsDBNull(8) ? null : reader.GetDateTime(8);
        return new LicensePreview(
            reader.GetString(1),
            reader.GetString(2),
            PlatformRules.StatusOf(activated, suspended, expires, Today),
            reader.GetInt32(3),
            reader.GetInt32(4),
            expires,
            reader.IsDBNull(6) ? null : reader.GetString(6),
            activated is not null);
    }

    /// <summary>
    /// شركة جديدة: يقرأ الترخيص (غير مستعمل، غير موقوف، غير منتهٍ) ليملأ الموقع منه طلب الإعداد.
    /// لا يستعمل الرمز؛ يُستعمل عند التفعيل من الحاسوب بعد اكتمال الإعداد.
    /// </summary>
    public async Task<SetupLicense> SetupAsync(string? code, string? address, CancellationToken cancellationToken, string? eulaVersion = null)
    {
        var normalized = PlatformRules.NormalizeLicenseCode(code) ?? throw Rejected();
        await using var connection = await platform.OpenAsync(cancellationToken);
        await using var command = new SqlCommand(
            $"""
            SELECT CompanyName, Kind, ExpiresAt, ActivatedAt, SuspendedAt,
                   CentralServer, CentralPort, CentralDatabase, CentralUser, CentralPasswordProtected, LicenseID
            FROM dbo.Licenses WHERE CodeHash = @hash AND {PlatformRules.UsableCodeSql};
            """,
            connection);
        command.Parameters.Add("@hash", SqlDbType.VarBinary, 32).Value = PlatformRules.HashCode(normalized);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken))
        {
            await reader.DisposeAsync();
            await VendorService.LogAsync(connection, null, null, "LicenseCodeRejected", PlatformRules.Hint(normalized), address, cancellationToken);
            throw Rejected();
        }

        DateOnly? expires = reader.IsDBNull(2) ? null : DateOnly.FromDateTime(reader.GetDateTime(2));
        if (!reader.IsDBNull(3)) throw new PlatformException("هذا الرمز مستعمل من قبل. لكل ترخيص رمز واحد يُستعمل مرة واحدة.", StatusCodes.Status409Conflict);
        if (!reader.IsDBNull(4)) throw new PlatformException("هذا الترخيص موقوف. تواصل مع مزوّد الخدمة.", StatusCodes.Status403Forbidden);
        if (expires is DateOnly date && date < Today) throw new PlatformException("انتهت مدة هذا الترخيص. تواصل مع مزوّد الخدمة.", StatusCodes.Status403Forbidden);

        var kind = reader.GetString(1);
        string? password = null;
        if (kind == PlatformRules.KindCentral)
        {
            try
            {
                password = protection.CreateProtector(VendorService.CentralPasswordPurpose).Unprotect(reader.GetString(9));
            }
            catch (System.Security.Cryptography.CryptographicException)
            {
                throw new PlatformException("تعذر قراءة اتصال المركز من الترخيص. تواصل مع مزوّد الخدمة.", StatusCodes.Status503ServiceUnavailable);
            }
        }

        var setup = new SetupLicense(
            reader.GetString(0),
            kind,
            reader.IsDBNull(5) ? null : reader.GetString(5),
            reader.IsDBNull(6) ? null : reader.GetInt32(6),
            reader.IsDBNull(7) ? null : reader.GetString(7),
            reader.IsDBNull(8) ? null : reader.GetString(8),
            password);
        var licenseId = reader.GetGuid(10);
        await reader.DisposeAsync();
        if (!string.IsNullOrEmpty(eulaVersion))
        {
            // دليل الموافقة: الإصدار والعنوان والوقت في سجل أحداث الترخيص (يظهر في صفحة البائع).
            await VendorService.LogAsync(connection, licenseId, null, "EulaAccepted", $"اتفاقية الترخيص {eulaVersion}", address, cancellationToken);
        }

        return setup;
    }

    /// <summary>
    /// يفعّل الرمز لشركة تعمل أصلاً: يتحقق أن قاعدة مركزها هي قاعدة الترخيص، وأن فروعها وأجهزتها ضمن الحد،
    /// ثم يسجلها ويُصدر رمز الانضمام ومفتاح الشركة. الرمز لا يُستعمل مرة ثانية.
    /// </summary>
    public async Task<ActivationResult> ActivateAsync(ActivationRequest request, string? address, CancellationToken cancellationToken)
    {
        var normalized = PlatformRules.NormalizeLicenseCode(request.Code) ?? throw Rejected();
        if (request.BusinessId == Guid.Empty || request.DeviceId == Guid.Empty)
        {
            throw new PlatformException("بيانات الشركة على هذا الحاسوب غير مكتملة.");
        }

        var businessName = (request.BusinessName ?? "").Trim();
        if (businessName.Length is 0 or > 200) throw new PlatformException("اسم الشركة على هذا الحاسوب غير صالح.");

        var branches = (request.Branches ?? Array.Empty<ActivationBranch>())
            .Where(branch => branch.BranchId != Guid.Empty)
            .GroupBy(branch => branch.BranchId)
            .Select(group => group.First())
            .Take(MaxListed)
            .ToList();
        var devices = (request.Devices ?? Array.Empty<ActivationDevice>())
            .Where(device => device.DeviceId != Guid.Empty && device.BranchId != Guid.Empty)
            .GroupBy(device => device.DeviceId)
            .Select(group => group.First())
            .Take(MaxListed)
            .ToList();
        if (branches.Count == 0) throw new PlatformException("لا توجد فروع فعالة لهذه الشركة.");

        await using var connection = await platform.OpenAsync(cancellationToken);
        await using var transaction = (SqlTransaction)await connection.BeginTransactionAsync(IsolationLevel.Serializable, cancellationToken);

        Guid licenseId;
        string kind;
        int maxBranches, maxDevices;
        DateOnly? expires;
        string? centralServer, centralDatabase;
        int? centralPort;
        await using (var read = new SqlCommand(
            $"""
            SELECT LicenseID, Kind, MaxBranches, MaxDevices, ExpiresAt, CentralServer, CentralPort, CentralDatabase, ActivatedAt, SuspendedAt
            FROM dbo.Licenses WITH (UPDLOCK, HOLDLOCK) WHERE CodeHash = @hash AND {PlatformRules.UsableCodeSql};
            """,
            connection,
            transaction))
        {
            read.Parameters.Add("@hash", SqlDbType.VarBinary, 32).Value = PlatformRules.HashCode(normalized);
            await using var reader = await read.ExecuteReaderAsync(cancellationToken);
            if (!await reader.ReadAsync(cancellationToken))
            {
                await reader.DisposeAsync();
                await transaction.RollbackAsync(cancellationToken);
                await VendorService.LogAsync(connection, null, null, "LicenseCodeRejected", PlatformRules.Hint(normalized), address, cancellationToken);
                throw Rejected();
            }

            licenseId = reader.GetGuid(0);
            kind = reader.GetString(1);
            maxBranches = reader.GetInt32(2);
            maxDevices = reader.GetInt32(3);
            expires = reader.IsDBNull(4) ? null : DateOnly.FromDateTime(reader.GetDateTime(4));
            centralServer = reader.IsDBNull(5) ? null : reader.GetString(5);
            centralPort = reader.IsDBNull(6) ? null : reader.GetInt32(6);
            centralDatabase = reader.IsDBNull(7) ? null : reader.GetString(7);
            var activated = !reader.IsDBNull(8);
            var suspended = !reader.IsDBNull(9);
            if (activated) throw new PlatformException("هذا الرمز مستعمل من قبل. لكل ترخيص رمز واحد يُستعمل مرة واحدة.", StatusCodes.Status409Conflict);
            if (suspended) throw new PlatformException("هذا الترخيص موقوف. تواصل مع مزوّد الخدمة.", StatusCodes.Status403Forbidden);
            if (expires is DateOnly date && date < Today) throw new PlatformException("انتهت مدة هذا الترخيص. تواصل مع مزوّد الخدمة.", StatusCodes.Status403Forbidden);
        }

        if (kind == PlatformRules.KindCentral
            && !PlatformRules.SameCentral(centralServer, centralPort, centralDatabase, request.CentralServer, request.CentralPort, request.CentralDatabase))
        {
            var actual = string.IsNullOrWhiteSpace(request.CentralDatabase)
                ? "هذا الحاسوب غير مربوط بقاعدة مركز"
                : $"هذا الحاسوب يعمل على قاعدة «{request.CentralDatabase}»";
            await LogAsync(connection, transaction, licenseId, "ActivationCentralMismatch", $"{request.CentralDatabase} @ {request.CentralServer}", address, cancellationToken);
            await transaction.CommitAsync(cancellationToken);
            throw new PlatformException($"{actual}، والترخيص لقاعدة «{centralDatabase}». تأكد أنك على حاسوب الشركة الصحيحة.", StatusCodes.Status409Conflict);
        }

        if (kind == PlatformRules.KindStandalone && devices.Any(device => device.Kind == "Phone"))
        {
            throw new PlatformException("ترخيص الفرع المستقل لا يشمل الموبايل. أوقف أجهزة الموبايل أو اطلب ترخيصاً مركزياً.", StatusCodes.Status409Conflict);
        }

        var limit = PlatformRules.LimitProblem(branches.Count, devices.Count, maxBranches, maxDevices);
        if (limit is not null)
        {
            await LogAsync(connection, transaction, licenseId, "ActivationOverLimit", $"{branches.Count} فروع، {devices.Count} أجهزة", address, cancellationToken);
            await transaction.CommitAsync(cancellationToken);
            throw new PlatformException(limit, StatusCodes.Status409Conflict);
        }

        await using (var taken = new SqlCommand("SELECT COUNT(*) FROM dbo.Companies WHERE BusinessID = @business;", connection, transaction))
        {
            taken.Parameters.Add("@business", SqlDbType.UniqueIdentifier).Value = request.BusinessId;
            if (Convert.ToInt32(await taken.ExecuteScalarAsync(cancellationToken)) > 0)
            {
                throw new PlatformException("هذه الشركة مفعّلة بترخيص آخر.", StatusCodes.Status409Conflict);
            }
        }

        var companyId = Guid.NewGuid();
        var joinCode = PlatformRules.NewJoinCode();
        var companyKey = PlatformRules.NewCompanyKey();
        await using (var insert = new SqlCommand(
            """
            INSERT INTO dbo.Companies (CompanyID, LicenseID, Name, BusinessID, JoinCodeProtected, JoinCodeHash, CompanyKeyHash, ActivatedByDeviceID)
            VALUES (@company, @license, @name, @business, @joinProtected, @joinHash, @keyHash, @device);
            UPDATE dbo.Licenses SET ActivatedAt = SYSUTCDATETIME(), UpdatedAt = SYSUTCDATETIME() WHERE LicenseID = @license;
            """,
            connection,
            transaction))
        {
            insert.Parameters.Add("@company", SqlDbType.UniqueIdentifier).Value = companyId;
            insert.Parameters.Add("@license", SqlDbType.UniqueIdentifier).Value = licenseId;
            insert.Parameters.Add("@name", SqlDbType.NVarChar, 200).Value = businessName;
            insert.Parameters.Add("@business", SqlDbType.UniqueIdentifier).Value = request.BusinessId;
            insert.Parameters.Add("@joinProtected", SqlDbType.NVarChar).Value = JoinProtector.Protect(joinCode);
            insert.Parameters.Add("@joinHash", SqlDbType.VarBinary, 32).Value = PlatformRules.HashSecret(joinCode);
            insert.Parameters.Add("@keyHash", SqlDbType.VarBinary, 32).Value = PlatformRules.HashSecret(companyKey);
            insert.Parameters.Add("@device", SqlDbType.UniqueIdentifier).Value = request.DeviceId;
            await insert.ExecuteNonQueryAsync(cancellationToken);
        }

        foreach (var branch in branches)
        {
            await using var command = new SqlCommand(
                "INSERT INTO dbo.CompanyBranches (CompanyID, BranchID, Name) VALUES (@company, @branch, @name);",
                connection,
                transaction);
            command.Parameters.Add("@company", SqlDbType.UniqueIdentifier).Value = companyId;
            command.Parameters.Add("@branch", SqlDbType.UniqueIdentifier).Value = branch.BranchId;
            command.Parameters.Add("@name", SqlDbType.NVarChar, 200).Value = Clip(branch.Name, 200) ?? "فرع";
            await command.ExecuteNonQueryAsync(cancellationToken);
        }

        foreach (var device in devices)
        {
            await using var command = new SqlCommand(
                """
                IF NOT EXISTS (SELECT 1 FROM dbo.CompanyDevices WHERE DeviceID = @device)
                    INSERT INTO dbo.CompanyDevices (DeviceID, CompanyID, BranchID, Kind, PosNumber, Name, LastSeenAt, LastSeenIp, FingerprintHash)
                    VALUES (@device, @company, @branch, @kind, @pos, @name,
                            CASE WHEN @device = @activating THEN SYSUTCDATETIME() END,
                            CASE WHEN @device = @activating THEN @address END,
                            CASE WHEN @device = @activating THEN @fingerprint END);
                """,
                connection,
                transaction);
            command.Parameters.Add("@device", SqlDbType.UniqueIdentifier).Value = device.DeviceId;
            command.Parameters.Add("@company", SqlDbType.UniqueIdentifier).Value = companyId;
            command.Parameters.Add("@branch", SqlDbType.UniqueIdentifier).Value = device.BranchId;
            command.Parameters.Add("@kind", SqlDbType.NVarChar, 20).Value = device.Kind == "Phone" ? "Phone" : "Computer";
            command.Parameters.Add("@pos", SqlDbType.Int).Value = device.PosNumber is int pos ? pos : DBNull.Value;
            command.Parameters.Add("@name", SqlDbType.NVarChar, 150).Value = Clip(device.Name, 150) ?? (device.PosNumber is int number ? $"نقطة {number}" : "جهاز");
            command.Parameters.Add("@activating", SqlDbType.UniqueIdentifier).Value = request.DeviceId;
            command.Parameters.Add("@address", SqlDbType.NVarChar, 64).Value = (object?)Clip(address, 64) ?? DBNull.Value;
            command.Parameters.Add("@fingerprint", SqlDbType.VarBinary, 32).Value = PlatformRules.NormalizeFingerprint(request.Fingerprint) is { } activatingFingerprint
                ? PlatformRules.HashSecret(activatingFingerprint)
                : DBNull.Value;
            await command.ExecuteNonQueryAsync(cancellationToken);
        }

        await LogAsync(connection, transaction, licenseId, "LicenseActivated", $"{businessName} — {branches.Count} فروع، {devices.Count} أجهزة", address, cancellationToken, companyId, request.DeviceId);
        await transaction.CommitAsync(cancellationToken);

        var view = new CompanyLicenseView(
            companyId,
            businessName,
            kind,
            PlatformRules.StatusActive,
            maxBranches,
            maxDevices,
            branches.Count,
            devices.Count,
            expires,
            DateTime.UtcNow,
            joinCode);
        view = view with { Signed = SignFor(companyId, request.DeviceId, request.Fingerprint, PlatformRules.StatusActive, expires) };
        return new ActivationResult(view, companyKey);
    }

    /// <summary>
    /// حالة الشركة لحاسوبها (بمفتاح الشركة). مع معرّف الجهاز وبصمته: يتحقق الموقع من الجهاز ويوقّع حالته.
    /// </summary>
    public async Task<CompanyLicenseView> CompanyAsync(CompanyAuthRequest request, CancellationToken cancellationToken, string? address = null, CompanyCentralResolver? centrals = null)
    {
        await using var connection = await platform.OpenAsync(cancellationToken);
        var view = await ReadCompanyAsync(connection, null, request, cancellationToken);
        if (centrals is not null && await centrals.SyncSlotsAsync(request.CompanyId, cancellationToken))
        {
            view = await ReadCompanyAsync(connection, null, request, cancellationToken);
        }

        if (request.DeviceId is not Guid deviceId || deviceId == Guid.Empty) return view;

        var deviceStatus = await TouchDeviceAsync(connection, request.CompanyId, deviceId, request.Fingerprint, address, cancellationToken);
        var status = view.Status == PlatformRules.StatusActive ? deviceStatus ?? view.Status : view.Status;
        return view with { Signed = SignFor(request.CompanyId, deviceId, request.Fingerprint, status, view.ExpiresAt) };
    }

    /// <summary>
    /// حاسوب بلا مفتاح شركة (جهاز كان يعمل قبل الترخيص، أو انضم لمركز شركة مفعّلة): يُعرف من سجل أجهزة الشركة.
    /// جهاز غير مسجّل ← 404 (ويُحسب في حد المحاولات). أول فحص يربط البصمة، وبعدها لا تُقبل بصمة أخرى.
    /// </summary>
    public async Task<DeviceLicenseView> DeviceAsync(DeviceStatusRequest request, string? address, CancellationToken cancellationToken, CompanyCentralResolver? centrals = null)
    {
        if (request.DeviceId == Guid.Empty) throw UnknownDevice();
        if (centrals is not null && request.BusinessId is Guid businessId && !await DeviceKnownAsync(request.DeviceId, cancellationToken))
        {
            // نقطة فعّالة في مركز شركة مفعّلة لم تُسجَّل بعد: تُسجَّل الآن ضمن الحد.
            await centrals.RegisterComputerFromCentralAsync(businessId, request.DeviceId, address, cancellationToken);
        }

        await using var connection = await platform.OpenAsync(cancellationToken);
        Guid companyId;
        string companyName;
        DateOnly? expires;
        string status;
        await using (var command = new SqlCommand(
            """
            SELECT company.CompanyID, company.Name, license.ExpiresAt, license.ActivatedAt, license.SuspendedAt
            FROM dbo.CompanyDevices AS device
            JOIN dbo.Companies AS company ON company.CompanyID = device.CompanyID
            JOIN dbo.Licenses AS license ON license.LicenseID = company.LicenseID
            WHERE device.DeviceID = @device;
            """,
            connection))
        {
            command.Parameters.Add("@device", SqlDbType.UniqueIdentifier).Value = request.DeviceId;
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            if (!await reader.ReadAsync(cancellationToken)) throw UnknownDevice();
            companyId = reader.GetGuid(0);
            companyName = reader.GetString(1);
            expires = reader.IsDBNull(2) ? null : DateOnly.FromDateTime(reader.GetDateTime(2));
            DateTime? activated = reader.IsDBNull(3) ? null : reader.GetDateTime(3);
            DateTime? suspended = reader.IsDBNull(4) ? null : reader.GetDateTime(4);
            status = PlatformRules.StatusOf(activated, suspended, expires, Today);
        }

        var deviceStatus = await TouchDeviceAsync(connection, companyId, request.DeviceId, request.Fingerprint, address, cancellationToken);
        if (status == PlatformRules.StatusActive && deviceStatus is not null) status = deviceStatus;
        return new DeviceLicenseView(companyId, companyName, status, expires, SignFor(companyId, request.DeviceId, request.Fingerprint, status, expires));
    }

    private async Task<bool> DeviceKnownAsync(Guid deviceId, CancellationToken cancellationToken)
    {
        await using var connection = await platform.OpenAsync(cancellationToken);
        await using var command = new SqlCommand("SELECT COUNT(*) FROM dbo.CompanyDevices WHERE DeviceID = @device;", connection);
        command.Parameters.Add("@device", SqlDbType.UniqueIdentifier).Value = deviceId;
        return Convert.ToInt32(await command.ExecuteScalarAsync(cancellationToken)) > 0;
    }

    private static PlatformException UnknownDevice() =>
        new("هذا الجهاز غير مسجّل في شركة مفعّلة. تواصل مع مزوّد الخدمة.", StatusCodes.Status404NotFound);

    private SignedLicenseStatus? SignFor(Guid companyId, Guid deviceId, string? fingerprint, string status, DateOnly? expires) =>
        signer.Sign(new LicenseStatusClaims(companyId, deviceId, PlatformRules.NormalizeFingerprint(fingerprint) ?? "", status, expires, DateTime.UtcNow));

    /// <summary>
    /// الجهاز في سجل الشركة: موقوف ← DeviceStopped؛ غير موجود ← DeviceUnknown؛ بصمة مختلفة عن المسجلة ← DeviceMismatch
    /// (مع تنبيه «نسخة مكررة» في صفحة البائع). أول بصمة تُسجَّل. null = الجهاز سليم.
    /// </summary>
    private static async Task<string?> TouchDeviceAsync(SqlConnection connection, Guid companyId, Guid deviceId, string? fingerprint, string? address, CancellationToken cancellationToken)
    {
        var normalized = PlatformRules.NormalizeFingerprint(fingerprint);
        bool active;
        byte[]? stored;
        await using (var read = new SqlCommand(
            "SELECT IsActive, FingerprintHash FROM dbo.CompanyDevices WHERE DeviceID = @device AND CompanyID = @company;",
            connection))
        {
            read.Parameters.Add("@device", SqlDbType.UniqueIdentifier).Value = deviceId;
            read.Parameters.Add("@company", SqlDbType.UniqueIdentifier).Value = companyId;
            await using var reader = await read.ExecuteReaderAsync(cancellationToken);
            if (!await reader.ReadAsync(cancellationToken)) return LicenseSignature.DeviceUnknown;
            active = reader.GetBoolean(0);
            stored = reader.IsDBNull(1) ? null : (byte[])reader.GetValue(1);
        }

        var hash = normalized is null ? null : PlatformRules.HashSecret(normalized);
        var mismatch = hash is null || (stored is not null && !stored.AsSpan().SequenceEqual(hash));
        await using (var update = new SqlCommand(
            """
            UPDATE dbo.CompanyDevices
            SET LastSeenAt = SYSUTCDATETIME(),
                LastSeenIp = @address,
                FingerprintHash = CASE WHEN FingerprintHash IS NULL THEN @hash ELSE FingerprintHash END,
                DuplicateFlaggedAt = CASE WHEN @mismatch = 1 THEN SYSUTCDATETIME() ELSE DuplicateFlaggedAt END
            WHERE DeviceID = @device AND CompanyID = @company;
            """,
            connection))
        {
            update.Parameters.Add("@address", SqlDbType.NVarChar, 64).Value = (object?)Clip(address, 64) ?? DBNull.Value;
            update.Parameters.Add("@hash", SqlDbType.VarBinary, 32).Value = (object?)hash ?? DBNull.Value;
            update.Parameters.Add("@mismatch", SqlDbType.Bit).Value = mismatch;
            update.Parameters.Add("@device", SqlDbType.UniqueIdentifier).Value = deviceId;
            update.Parameters.Add("@company", SqlDbType.UniqueIdentifier).Value = companyId;
            await update.ExecuteNonQueryAsync(cancellationToken);
        }

        if (mismatch)
        {
            await VendorService.LogAsync(connection, null, companyId, "FingerprintMismatch", deviceId.ToString(), address, cancellationToken);
            return LicenseSignature.DeviceMismatch;
        }

        return active ? null : LicenseSignature.DeviceStopped;
    }

    /// <summary>
    /// صفحة البائع (المالك 4 ديسمبر): عرض رمز شركة مفعّلة أو تجديده من أي جهاز، بعد دخول البائع.
    /// كل عرض وكل تجديد يُسجَّل في سجل الأحداث. رمز لا يُفك تشفيره (مفاتيح حماية تغيرت) يُجدَّد.
    /// </summary>
    public async Task<VendorJoinCode> VendorJoinCodeAsync(Guid licenseId, bool renew, string? address, CancellationToken cancellationToken)
    {
        await using var connection = await platform.OpenAsync(cancellationToken);
        await using var transaction = (SqlTransaction)await connection.BeginTransactionAsync(cancellationToken);
        Guid companyId;
        string companyName;
        string? joinCode = null;
        await using (var read = new SqlCommand(
            """
            SELECT company.CompanyID, COALESCE(company.DisplayName, company.Name), company.JoinCodeProtected
            FROM dbo.Companies AS company WITH (UPDLOCK)
            WHERE company.LicenseID = @license;
            """,
            connection,
            transaction))
        {
            read.Parameters.Add("@license", SqlDbType.UniqueIdentifier).Value = licenseId;
            await using var reader = await read.ExecuteReaderAsync(cancellationToken);
            if (!await reader.ReadAsync(cancellationToken))
            {
                throw new PlatformException("هذا الترخيص لم يُفعَّل بعد، فلا توجد شركة ولا رمز.", StatusCodes.Status404NotFound);
            }

            companyId = reader.GetGuid(0);
            companyName = reader.GetString(1);
            if (!renew && !reader.IsDBNull(2))
            {
                try
                {
                    joinCode = JoinProtector.Unprotect(reader.GetString(2));
                }
                catch (System.Security.Cryptography.CryptographicException)
                {
                    joinCode = null;
                }
            }
        }

        var renewed = joinCode is null;
        if (renewed)
        {
            joinCode = PlatformRules.NewJoinCode();
            await using var update = new SqlCommand(
                """
                UPDATE dbo.Companies
                SET JoinCodeProtected = @protected, JoinCodeHash = @hash, JoinCodeVersion = JoinCodeVersion + 1
                WHERE CompanyID = @company;
                """,
                connection,
                transaction);
            update.Parameters.Add("@protected", SqlDbType.NVarChar).Value = JoinProtector.Protect(joinCode);
            update.Parameters.Add("@hash", SqlDbType.VarBinary, 32).Value = PlatformRules.HashSecret(joinCode);
            update.Parameters.Add("@company", SqlDbType.UniqueIdentifier).Value = companyId;
            await update.ExecuteNonQueryAsync(cancellationToken);
        }

        await LogAsync(connection, transaction, licenseId, renewed ? "JoinCodeRenewedByVendor" : "JoinCodeViewedByVendor", companyName, address, cancellationToken, companyId);
        await transaction.CommitAsync(cancellationToken);
        return new VendorJoinCode(companyName, joinCode!, renewed);
    }

    /// <summary>
    /// QR ربط جهاز من صفحة البائع (طلب المالك 14 ديسمبر 2026): تذكرة XQ- قصيرة لجهاز واحد لشركة هذا الترخيص.
    /// الترخيص يجب أن يكون مفعّلاً وغير موقوف.
    /// </summary>
    public async Task<VendorLinkQr> VendorLinkQrAsync(Guid licenseId, string? address, CancellationToken cancellationToken)
    {
        await using var connection = await platform.OpenAsync(cancellationToken);
        Guid companyId;
        string companyName;
        await using (var read = new SqlCommand(
            """
            SELECT company.CompanyID, COALESCE(company.DisplayName, company.Name), license.SuspendedAt
            FROM dbo.Companies AS company
            JOIN dbo.Licenses AS license ON license.LicenseID = company.LicenseID
            WHERE company.LicenseID = @license;
            """,
            connection))
        {
            read.Parameters.Add("@license", SqlDbType.UniqueIdentifier).Value = licenseId;
            await using var reader = await read.ExecuteReaderAsync(cancellationToken);
            if (!await reader.ReadAsync(cancellationToken))
            {
                throw new PlatformException("هذا الترخيص لم يُفعَّل بعد، فلا توجد شركة لربط الأجهزة بها.", StatusCodes.Status404NotFound);
            }

            if (!reader.IsDBNull(2)) throw new PlatformException("الترخيص موقوف. استأنفه أولاً.", StatusCodes.Status409Conflict);
            companyId = reader.GetGuid(0);
            companyName = reader.GetString(1);
        }

        var (ticket, expiresAt) = CompanyCentralResolver.IssueLinkTicket(companyId);
        await VendorService.LogAsync(connection, licenseId, companyId, "DeviceLinkQrIssued", companyName, address, cancellationToken);
        return new VendorLinkQr(companyName, ticket, expiresAt);
    }

    /// <summary>
    /// «إضافة موبايل جديد» من شاشة الترخيص على حاسوب الشركة (المالك 16 ديسمبر 2026): نفس تذكرة XQ- التي تصدرها
    /// صفحة البائع، بمفتاح الشركة. الموبايل يمسحها، يختار الفرع، ثم يدخل الموظف.
    /// </summary>
    public async Task<DeviceLinkQr> CompanyLinkQrAsync(CompanyAuthRequest request, string origin, string? address, CancellationToken cancellationToken)
    {
        await using var connection = await platform.OpenAsync(cancellationToken);
        var company = await ReadCompanyAsync(connection, null, request, cancellationToken);
        if (company.Status != PlatformRules.StatusActive)
        {
            throw new PlatformException("الترخيص غير فعّال (موقوف أو منتهٍ). تواصل مع مزوّد الخدمة.", StatusCodes.Status409Conflict);
        }

        var (ticket, expiresAt) = CompanyCentralResolver.IssueLinkTicket(request.CompanyId);
        await VendorService.LogAsync(connection, null, request.CompanyId, "DeviceLinkQrIssuedByCompany", company.CompanyName, address, cancellationToken);
        return new DeviceLinkQr(ticket, expiresAt, origin);
    }

    public Task<CompanyLicenseView> RenewJoinCodeAsync(CompanyAuthRequest request, string? address, CancellationToken cancellationToken) =>
        RenewJoinCodeCoreAsync(request.CompanyId, (connection, transaction) => ReadCompanyAsync(connection, transaction, request, cancellationToken), address, cancellationToken);

    /// <summary>
    /// الجهاز التابع على الموقع (موبايل/حاسوب بلا برنامج فرع): شركته معروفة من سجل أجهزتها (CompanyCentralResolver)،
    /// فلا يحمل مفتاح الشركة. حالة ترخيص شركته للقراءة، ومدير النظام فقط (تتحقق منه نقطة النهاية).
    /// </summary>
    public async Task<CompanyLicenseView> CompanyForFollowerAsync(Guid companyId, CancellationToken cancellationToken, CompanyCentralResolver? centrals = null)
    {
        if (centrals is not null) await centrals.SyncSlotsAsync(companyId, cancellationToken);
        await using var connection = await platform.OpenAsync(cancellationToken);
        return await ReadCompanyByIdAsync(connection, null, companyId, null, cancellationToken);
    }

    public Task<CompanyLicenseView> RenewJoinCodeForFollowerAsync(Guid companyId, string? address, CancellationToken cancellationToken) =>
        RenewJoinCodeCoreAsync(companyId, (connection, transaction) => ReadCompanyByIdAsync(connection, transaction, companyId, null, cancellationToken), address, cancellationToken);

    private async Task<CompanyLicenseView> RenewJoinCodeCoreAsync(
        Guid companyId,
        Func<SqlConnection, SqlTransaction, Task<CompanyLicenseView>> read,
        string? address,
        CancellationToken cancellationToken)
    {
        await using var connection = await platform.OpenAsync(cancellationToken);
        await using var transaction = (SqlTransaction)await connection.BeginTransactionAsync(cancellationToken);
        var current = await read(connection, transaction);
        var joinCode = PlatformRules.NewJoinCode();
        await using (var update = new SqlCommand(
            """
            UPDATE dbo.Companies
            SET JoinCodeProtected = @protected, JoinCodeHash = @hash, JoinCodeVersion = JoinCodeVersion + 1
            WHERE CompanyID = @company;
            """,
            connection,
            transaction))
        {
            update.Parameters.Add("@protected", SqlDbType.NVarChar).Value = JoinProtector.Protect(joinCode);
            update.Parameters.Add("@hash", SqlDbType.VarBinary, 32).Value = PlatformRules.HashSecret(joinCode);
            update.Parameters.Add("@company", SqlDbType.UniqueIdentifier).Value = companyId;
            await update.ExecuteNonQueryAsync(cancellationToken);
        }

        await LogAsync(connection, transaction, null, "JoinCodeRenewed", current.CompanyName, address, cancellationToken, companyId);
        await transaction.CommitAsync(cancellationToken);
        return current with { JoinCode = joinCode };
    }

    private async Task<CompanyLicenseView> ReadCompanyAsync(SqlConnection connection, SqlTransaction? transaction, CompanyAuthRequest request, CancellationToken cancellationToken)
    {
        if (request.CompanyId == Guid.Empty || string.IsNullOrWhiteSpace(request.CompanyKey))
        {
            throw new PlatformException("هذا الحاسوب غير مفعّل بترخيص.", StatusCodes.Status401Unauthorized);
        }

        return await ReadCompanyByIdAsync(connection, transaction, request.CompanyId, PlatformRules.HashSecret(request.CompanyKey.Trim()), cancellationToken);
    }

    /// <summary>keyHash = null: الشركة معروفة من سجل الأجهزة (الجهاز التابع على الموقع)، بلا مفتاح.</summary>
    private async Task<CompanyLicenseView> ReadCompanyByIdAsync(SqlConnection connection, SqlTransaction? transaction, Guid companyId, byte[]? keyHash, CancellationToken cancellationToken)
    {
        await using var command = new SqlCommand(
            $"""
            SELECT company.Name, license.Kind, license.MaxBranches, license.MaxDevices, license.ExpiresAt,
                   license.ActivatedAt, license.SuspendedAt, company.JoinCodeProtected,
                   (SELECT COUNT(*) FROM dbo.CompanyBranches AS branch WHERE branch.CompanyID = company.CompanyID),
                   (SELECT COUNT(*) FROM dbo.CompanyDevices WHERE CompanyID = company.CompanyID AND {LicenseSlots.CountedSql})
            FROM dbo.Companies AS company
            JOIN dbo.Licenses AS license ON license.LicenseID = company.LicenseID
            WHERE company.CompanyID = @company AND (@key IS NULL OR company.CompanyKeyHash = @key);
            """,
            connection,
            transaction);
        command.Parameters.Add("@company", SqlDbType.UniqueIdentifier).Value = companyId;
        command.Parameters.Add("@key", SqlDbType.VarBinary, 32).Value = (object?)keyHash ?? DBNull.Value;
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken))
        {
            throw new PlatformException("تفعيل هذا الحاسوب غير معروف على الموقع. فعّل الترخيص من جديد.", StatusCodes.Status401Unauthorized);
        }

        DateOnly? expires = reader.IsDBNull(4) ? null : DateOnly.FromDateTime(reader.GetDateTime(4));
        DateTime? activated = reader.IsDBNull(5) ? null : DateTime.SpecifyKind(reader.GetDateTime(5), DateTimeKind.Utc);
        DateTime? suspended = reader.IsDBNull(6) ? null : reader.GetDateTime(6);
        string? joinCode = null;
        if (!reader.IsDBNull(7))
        {
            try
            {
                joinCode = JoinProtector.Unprotect(reader.GetString(7));
            }
            catch (System.Security.Cryptography.CryptographicException)
            {
                joinCode = null;
            }
        }

        return new CompanyLicenseView(
            companyId,
            reader.GetString(0),
            reader.GetString(1),
            PlatformRules.StatusOf(activated, suspended, expires, Today),
            reader.GetInt32(2),
            reader.GetInt32(3),
            reader.GetInt32(8),
            reader.GetInt32(9),
            expires,
            activated,
            joinCode);
    }

    private static async Task LogAsync(
        SqlConnection connection,
        SqlTransaction transaction,
        Guid? licenseId,
        string type,
        string? detail,
        string? address,
        CancellationToken cancellationToken,
        Guid? companyId = null,
        Guid? deviceId = null)
    {
        await using var command = new SqlCommand(
            """
            INSERT INTO dbo.LicenseEvents (LicenseID, CompanyID, DeviceID, EventType, Detail, Address)
            VALUES (COALESCE(@license, (SELECT LicenseID FROM dbo.Companies WHERE CompanyID = @company)), @company, @device, @type, @detail, @address);
            """,
            connection,
            transaction);
        command.Parameters.Add("@license", SqlDbType.UniqueIdentifier).Value = (object?)licenseId ?? DBNull.Value;
        command.Parameters.Add("@company", SqlDbType.UniqueIdentifier).Value = (object?)companyId ?? DBNull.Value;
        command.Parameters.Add("@device", SqlDbType.UniqueIdentifier).Value = (object?)deviceId ?? DBNull.Value;
        command.Parameters.Add("@type", SqlDbType.NVarChar, 40).Value = type;
        command.Parameters.Add("@detail", SqlDbType.NVarChar, 500).Value = (object?)Clip(detail, 500) ?? DBNull.Value;
        command.Parameters.Add("@address", SqlDbType.NVarChar, 64).Value = (object?)Clip(address, 64) ?? DBNull.Value;
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    private static PlatformException Rejected() =>
        new("رمز الترخيص غير صحيح. تأكد من كتابته كما وصلك.", StatusCodes.Status404NotFound);

    private static DateOnly Today => DateOnly.FromDateTime(DateTime.UtcNow);

    private static string? Clip(string? value, int max)
    {
        var text = value?.Trim();
        return string.IsNullOrEmpty(text) ? null : text.Length > max ? text[..max] : text;
    }
}

public sealed record VendorJoinCode(string CompanyName, string JoinCode, bool Renewed);
public sealed record VendorLinkQr(string CompanyName, string Ticket, DateTime ExpiresAt);

/// <summary>QR «إضافة موبايل جديد»: التذكرة ورابط الموقع الذي يفتحه الموبايل (‎/?link=‎).</summary>
public sealed record DeviceLinkQr(string Ticket, DateTime ExpiresAt, string Origin);
