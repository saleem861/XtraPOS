using System.Text.Json;
using Microsoft.AspNetCore.DataProtection;

namespace XtraPOS.Api.Platform;

/// <summary>
/// بوابة الترخيص على حاسوب الشركة: بلا ترخيص سليم لا يعمل البيع ولا الجرد ولا التقارير.
/// يبقى مسموحاً فقط: الدخول، الإعداد، الترخيص، التحديث، وإعادة تهيئة الجهاز.
/// </summary>
public static class LicenseGateRules
{
    public const string ModeEnforced = "Enforced";
    public const string ModeLegacy = "Legacy";

    public const string StateLicensed = "Licensed";
    public const string StateLegacy = "Legacy";
    public const string StateNotActivated = "NotActivated";
    public const string StateSuspended = "Suspended";
    public const string StateExpired = "Expired";
    public const string StateRevoked = "Revoked";
    public const string StateOffline = "OfflineTooLong";
    public const string StateClock = "ClockMovedBack";
    public const string StateInvalid = "Invalid";
    public const string StateNotRegistered = "NotRegistered";
    public const string StateDevice = "DeviceNotRegistered";
    public const string StateDeviceStopped = "DeviceStopped";

    /// <summary>الموقع رفض مفتاح هذا الحاسوب (ترخيص محذوف أو مفتاح غير معروف).</summary>
    public const string SiteStatusRevoked = "Revoked";

    public const string BlockedCode = "LicenseRequired";

    public static readonly TimeSpan OfflineAllowance = TimeSpan.FromDays(7);
    private static readonly TimeSpan ClockTolerance = TimeSpan.FromMinutes(10);

    public static LicenseGateStatus Evaluate(LicenseGateInput input)
    {
        if (!input.Enforced)
        {
            return new LicenseGateStatus(StateLicensed, false, null, null, null, null);
        }

        if (input.SigningEnabled)
        {
            return EvaluateSigned(input);
        }

        var file = input.File;
        if (file is null && input.Claims is not null)
        {
            // حاسوب بلا ملف ترخيص سجّله الموقع على شركة مفعّلة (حالة موقّعة لهذه البصمة): يعمل بها دون رمز.
            return EvaluateSigned(input);
        }

        if (file is null)
        {
            return input.Mode == ModeLegacy
                ? new LicenseGateStatus(StateLegacy, false, "هذا الجهاز يعمل قبل نظام الترخيص، ولم يُفعَّل بترخيص VellPOS بعد.", null, null, null)
                : Blocked(StateNotActivated, "هذا الحاسوب غير مفعّل بترخيص VellPOS. ادخل بحساب المدير وفعّل الترخيص من «ترخيص VellPOS».", null);
        }

        if (!input.FileReadable)
        {
            return Blocked(StateInvalid, "ملف الترخيص على هذا الحاسوب غير صالح (قد يكون منسوخاً من حاسوب آخر). فعّل الترخيص من جديد.", file);
        }

        if (string.Equals(file.LastStatus, PlatformRules.StatusSuspended, StringComparison.OrdinalIgnoreCase))
        {
            return Blocked(StateSuspended, "أوقف مزوّد الخدمة هذا الترخيص. تواصل مع مزوّد الخدمة.", file);
        }

        if (string.Equals(file.LastStatus, PlatformRules.StatusExpired, StringComparison.OrdinalIgnoreCase)
            || (file.ExpiresAt is DateOnly expires && expires < input.Today))
        {
            return Blocked(StateExpired, "انتهى الترخيص. تواصل مع مزوّد الخدمة.", file);
        }

        if (string.Equals(file.LastStatus, SiteStatusRevoked, StringComparison.OrdinalIgnoreCase))
        {
            return Blocked(StateRevoked, "تفعيل هذا الحاسوب غير معروف على موقع الترخيص. تواصل مع مزوّد الخدمة.", file);
        }

        if (file.LastVerifiedAt is not DateTime verified)
        {
            return Blocked(StateOffline, "لم يتحقق هذا الحاسوب من الترخيص بعد. صِل الإنترنت ثم أعد المحاولة.", file);
        }

        if (verified - input.UtcNow > ClockTolerance)
        {
            return Blocked(StateClock, "تاريخ هذا الحاسوب أقدم من آخر فحص للترخيص. صحّح التاريخ والوقت ثم أعد المحاولة.", file);
        }

        if (input.UtcNow - verified > OfflineAllowance)
        {
            return Blocked(StateOffline, "لم يتصل هذا الحاسوب بموقع الترخيص منذ أكثر من 7 أيام. صِل الإنترنت ثم أعد المحاولة.", file);
        }

        return new LicenseGateStatus(StateLicensed, false, null, file.CompanyName, file.ExpiresAt, file.LastVerifiedAt);
    }

    /// <summary>
    /// الخطوة (ج): لا يُوثق إلا بحالة وقّعها الموقع لهذا الجهاز وبصمته. ملفات الحاسوب وحدها لا تكفي،
    /// فلا يفيد تعديلها ولا نسخها. الجهاز القديم بلا ترخيص يعمل فقط إن كان مسجّلاً في شركة مفعّلة على الموقع.
    /// </summary>
    private static LicenseGateStatus EvaluateSigned(LicenseGateInput input)
    {
        var file = input.File;
        if (file is not null && !input.FileReadable)
        {
            return Blocked(StateInvalid, "ملف الترخيص على هذا الحاسوب غير صالح (قد يكون منسوخاً من حاسوب آخر). فعّل الترخيص من جديد.", file);
        }

        var claims = input.Claims;
        if (claims is null)
        {
            if (file is not null)
            {
                return Blocked(StateOffline, "لم يتحقق هذا الحاسوب من الترخيص بعد. صِل الإنترنت ثم اضغط «إعادة الفحص».", file);
            }

            return input.Mode == ModeLegacy
                ? Blocked(StateNotRegistered, "هذا الجهاز غير مسجّل في ترخيص شركة مفعّل. صِل الإنترنت واضغط «إعادة الفحص»، أو تواصل مع مزوّد الخدمة.", null)
                : Blocked(StateNotActivated, "هذا الحاسوب غير مفعّل بترخيص VellPOS. ادخل بحساب المدير وفعّل الترخيص من «ترخيص VellPOS».", null);
        }

        if (file is not null && claims.CompanyId != file.CompanyId)
        {
            return Blocked(StateInvalid, "ملف الترخيص على هذا الحاسوب غير صالح. فعّل الترخيص من جديد.", file);
        }

        var company = file?.CompanyName ?? input.CompanyName;
        LicenseGateStatus Stop(string state, string message) => new(state, true, message, company, claims.ExpiresAt, claims.IssuedAt);

        if (!string.Equals(claims.Fingerprint, input.Fingerprint, StringComparison.OrdinalIgnoreCase))
        {
            return Stop(StateDevice, "هذا الجهاز غير مسجّل (البرنامج منقول من حاسوب آخر). أعد الإعداد من الموقع.");
        }

        switch (claims.Status)
        {
            case PlatformRules.StatusSuspended:
                return Stop(StateSuspended, "أوقف مزوّد الخدمة هذا الترخيص. تواصل مع مزوّد الخدمة.");
            case PlatformRules.StatusExpired:
                return Stop(StateExpired, "انتهى الترخيص. تواصل مع مزوّد الخدمة.");
            case LicenseSignature.DeviceStopped:
                return Stop(StateDeviceStopped, "أوقف مزوّد الخدمة هذا الجهاز. تواصل مع مزوّد الخدمة.");
            case LicenseSignature.DeviceMismatch:
                return Stop(StateDevice, "هذا الجهاز مسجّل ببصمة حاسوب آخر. تواصل مع مزوّد الخدمة.");
            case LicenseSignature.DeviceUnknown:
                return Stop(StateDevice, "هذا الجهاز غير مسجّل في ترخيص الشركة. تواصل مع مزوّد الخدمة.");
            case PlatformRules.StatusActive:
                break;
            default:
                return Stop(StateRevoked, "حالة الترخيص غير معروفة. تواصل مع مزوّد الخدمة.");
        }

        if (claims.ExpiresAt is DateOnly expires && expires < input.Today)
        {
            return Stop(StateExpired, "انتهى الترخيص. تواصل مع مزوّد الخدمة.");
        }

        if (claims.IssuedAt - input.UtcNow > ClockTolerance)
        {
            return Stop(StateClock, "تاريخ هذا الحاسوب أقدم من آخر فحص للترخيص. صحّح التاريخ والوقت ثم أعد المحاولة.");
        }

        if (input.UtcNow - claims.IssuedAt > OfflineAllowance)
        {
            return Stop(StateOffline, "لم يتصل هذا الحاسوب بموقع الترخيص منذ أكثر من 7 أيام. صِل الإنترنت ثم اضغط «إعادة الفحص».");
        }

        return new LicenseGateStatus(StateLicensed, false, null, company, claims.ExpiresAt, claims.IssuedAt);
    }

    private static LicenseGateStatus Blocked(string state, string message, LocalLicenseFile? file) =>
        new(state, true, message, file?.CompanyName, file?.ExpiresAt, file?.LastVerifiedAt);

    /// <summary>
    /// مسارات تبقى مفتوحة حين يكون الترخيص غير سليم: الدخول، الإعداد، الترخيص، التحديث، وإعادة التهيئة.
    /// كل ما سواها تحت /api يُرفض.
    /// </summary>
    public static bool IsAllowedWhenBlocked(PathString path)
    {
        if (!path.StartsWithSegments("/api")) return true;
        foreach (var prefix in AllowedPrefixes)
        {
            if (path.StartsWithSegments(prefix, StringComparison.OrdinalIgnoreCase)) return true;
        }

        return false;
    }

    private static readonly string[] AllowedPrefixes =
    [
        "/api/auth",
        "/api/bootstrap",
        "/api/setup",
        "/api/branch-agent",
        "/api/license",
        "/api/license-gate",
        "/api/local-update",
        "/api/diagnostics",
        "/api/device/current",
        "/api/device/reset",
        "/api/device/heartbeat",
        "/api/device/local-registration",
    ];

    /// <summary>
    /// القرار مرة واحدة عند أول تشغيل لنسخة فيها البوابة: جهاز كان مُعدّاً من قبل ← «قديم» (يعمل حتى يُفعَّل)؛
    /// غير ذلك ← «مُلزَم». لا يتغير القرار بعدها (ولا بإعادة التهيئة).
    /// </summary>
    public static string DecideMode(bool alreadyConfigured, bool hasLicenseFile) =>
        alreadyConfigured && !hasLicenseFile ? ModeLegacy : ModeEnforced;

    /// <summary>
    /// جهاز يعمل من قبل: علامة الإعداد، أو أي ملف لا يكتبه إلا جهاز عمل فعلاً (جلسة نقطة البيع، قواعد الأجهزة). أي واحد منها يكفي، فلا يُقفل فرع حي بسبب ملف ناقص.
    /// </summary>
    public static bool LooksConfigured(string contentRoot)
    {
        var data = Path.Combine(contentRoot, "App_Data");
        return Setup.InstallationState.IsConfigured(contentRoot)
            || File.Exists(Path.Combine(data, "local-pos-session.json"))
            || File.Exists(Path.Combine(data, "device-databases.json"));
    }
}

public sealed record LicenseGateInput(
    bool Enforced,
    string Mode,
    LocalLicenseFile? File,
    bool FileReadable,
    DateTime UtcNow,
    DateOnly Today,
    bool SigningEnabled = false,
    LicenseStatusClaims? Claims = null,
    string Fingerprint = "",
    string? CompanyName = null);

/// <summary>آخر حالة موقّعة من الموقع لهذا الحاسوب: App_Data/license-status.json.</summary>
public sealed class LicenseStatusFile
{
    public string Payload { get; set; } = "";
    public string Signature { get; set; } = "";
    public string? CompanyName { get; set; }
}

public sealed record LicenseGateStatus(
    string State,
    bool Blocked,
    string? Message,
    string? CompanyName,
    DateOnly? ExpiresAt,
    DateTime? LastVerifiedAt);

/// <summary>ملف القرار: ProgramData\XtraPOS\license-gate.json (خارج مجلد البرنامج، فيبقى بعد إعادة التثبيت).</summary>
public sealed class LicenseGateMarker
{
    public string Mode { get; set; } = LicenseGateRules.ModeEnforced;
    public DateTime DecidedAt { get; set; }

    public static string DefaultPath() =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "XtraPOS", "license-gate.json");

    public static string Ensure(string path, bool alreadyConfigured, bool hasLicenseFile)
    {
        try
        {
            if (File.Exists(path))
            {
                var existing = JsonSerializer.Deserialize<LicenseGateMarker>(File.ReadAllText(path));
                if (existing?.Mode is LicenseGateRules.ModeLegacy or LicenseGateRules.ModeEnforced) return existing.Mode;
            }
        }
        catch (Exception exception) when (exception is IOException or JsonException or UnauthorizedAccessException)
        {
            // ملف تالف: لا يُعاد القرار إلى «قديم»؛ يُكتب «مُلزَم».
            return Write(path, LicenseGateRules.ModeEnforced);
        }

        return Write(path, LicenseGateRules.DecideMode(alreadyConfigured, hasLicenseFile));
    }

    private static string Write(string path, string mode)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, JsonSerializer.Serialize(new LicenseGateMarker { Mode = mode, DecidedAt = DateTime.UtcNow }));
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            // لا يمنع التشغيل؛ يُعاد القرار في التشغيل القادم.
        }

        return mode;
    }
}

/// <summary>ملف الترخيص App_Data/license.json: قراءة وكتابة مشتركة بين خدمة الترخيص والبوابة.</summary>
public sealed class LocalLicenseFileStore(IHostEnvironment environment)
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { WriteIndented = true };
    private static readonly SemaphoreSlim FileGate = new(1, 1);

    public string FilePath => Path.Combine(environment.ContentRootPath, "App_Data", "license.json");

    public bool Exists => File.Exists(FilePath);

    public async Task<LocalLicenseFile?> ReadAsync(CancellationToken cancellationToken)
    {
        if (!File.Exists(FilePath)) return null;
        await FileGate.WaitAsync(cancellationToken);
        try
        {
            await using var stream = File.OpenRead(FilePath);
            var file = await JsonSerializer.DeserializeAsync<LocalLicenseFile>(stream, Json, cancellationToken);
            return file is { CompanyId: var id } && id != Guid.Empty && !string.IsNullOrEmpty(file.CompanyKeyProtected) ? file : null;
        }
        catch (JsonException)
        {
            return null;
        }
        finally
        {
            FileGate.Release();
        }
    }

    public string StatusPath => Path.Combine(environment.ContentRootPath, "App_Data", "license-status.json");

    public async Task<LicenseStatusFile?> ReadStatusAsync(CancellationToken cancellationToken)
    {
        if (!File.Exists(StatusPath)) return null;
        await FileGate.WaitAsync(cancellationToken);
        try
        {
            await using var stream = File.OpenRead(StatusPath);
            return await JsonSerializer.DeserializeAsync<LicenseStatusFile>(stream, Json, cancellationToken);
        }
        catch (JsonException)
        {
            return null;
        }
        finally
        {
            FileGate.Release();
        }
    }

    public async Task WriteStatusAsync(LicenseStatusFile status, CancellationToken cancellationToken)
    {
        await FileGate.WaitAsync(cancellationToken);
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(StatusPath)!);
            var temporary = StatusPath + ".tmp";
            await File.WriteAllTextAsync(temporary, JsonSerializer.Serialize(status, Json), cancellationToken);
            File.Move(temporary, StatusPath, overwrite: true);
        }
        finally
        {
            FileGate.Release();
        }
    }

    public async Task WriteAsync(LocalLicenseFile file, CancellationToken cancellationToken)
    {
        await FileGate.WaitAsync(cancellationToken);
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
            var temporary = FilePath + ".tmp";
            await File.WriteAllTextAsync(temporary, JsonSerializer.Serialize(file, Json), cancellationToken);
            File.Move(temporary, FilePath, overwrite: true);
        }
        finally
        {
            FileGate.Release();
        }
    }
}

/// <summary>
/// حالة البوابة الحالية في الذاكرة. يُعاد تحميل ملف الترخيص كل دقيقة أو فور تغيّره من خدمة الترخيص،
/// وتُحسب الحالة عند كل طلب (التاريخ والأيام السبعة تتغير مع الوقت).
/// </summary>
public sealed class LicenseGateMonitor(
    LocalLicenseFileStore files,
    IDataProtectionProvider protection,
    bool enforced,
    string mode,
    string? publicKeyPem = null,
    string? fingerprint = null,
    bool? enforceSigned = null)
{
    private readonly bool _enforceSigned = enforceSigned ?? LicenseSignature.EnforceSigned;
    private readonly string _publicKey = publicKeyPem ?? LicenseSignature.PublicKeyPem;
    private readonly string _fingerprint = fingerprint ?? (enforced ? MachineFingerprint.Current : "");
    private LicenseStatusClaims? _claims;
    private string? _statusCompany;

    /// <summary>الحاسوب يطلب حالته الموقّعة من الموقع (يُسجَّل وتُربط بصمته).</summary>
    public bool SigningEnabled => !string.IsNullOrWhiteSpace(_publicKey);

    /// <summary>البوابة تحكم من الحالة الموقّعة وحدها (المرحلة الثانية).</summary>
    public bool SignedEnforced => SigningEnabled && _enforceSigned;

    private static readonly TimeSpan ReloadEvery = TimeSpan.FromMinutes(1);
    private readonly object _sync = new();
    private LocalLicenseFile? _file;
    private bool _readable;
    private DateTime _loadedAt = DateTime.MinValue;

    public bool Enforced => enforced;
    public string Mode => mode;

    public async Task<LicenseGateStatus> CurrentAsync(CancellationToken cancellationToken)
    {
        if (!enforced) return LicenseGateRules.Evaluate(new LicenseGateInput(false, mode, null, false, DateTime.UtcNow, DateOnly.FromDateTime(DateTime.Now)));

        bool reload;
        lock (_sync) reload = DateTime.UtcNow - _loadedAt > ReloadEvery;
        if (reload) await ReloadAsync(cancellationToken);

        LocalLicenseFile? file;
        bool readable;
        LicenseStatusClaims? claims;
        string? statusCompany;
        lock (_sync)
        {
            file = _file;
            readable = _readable;
            claims = _claims;
            statusCompany = _statusCompany;
        }

        return LicenseGateRules.Evaluate(new LicenseGateInput(
            true, mode, file, readable, DateTime.UtcNow, DateOnly.FromDateTime(DateTime.Now),
            SignedEnforced, claims, _fingerprint, statusCompany));
    }

    public async Task ReloadAsync(CancellationToken cancellationToken)
    {
        var file = await files.ReadAsync(cancellationToken);
        var readable = file is not null && CanUnprotect(file.CompanyKeyProtected);
        var status = SigningEnabled ? await files.ReadStatusAsync(cancellationToken) : null;
        var claims = status is null ? null : LicenseSignature.Verify(new SignedLicenseStatus(status.Payload, status.Signature), _publicKey);
        if (!SignedEnforced && file is not null && readable && file.LastVerifiedAt is null)
        {
            // ملف من نسخة قبل البوابة: مهلة 7 أيام من الآن حتى أول فحص ناجح على الموقع.
            file.LastVerifiedAt = DateTime.UtcNow;
            await files.WriteAsync(file, cancellationToken);
        }

        lock (_sync)
        {
            _file = file;
            _readable = readable;
            _claims = claims;
            _statusCompany = status?.CompanyName;
            _loadedAt = DateTime.UtcNow;
        }
    }

    private bool CanUnprotect(string value) =>
        LocalLicenseService.TryUnprotectKey(protection.CreateProtector(LocalLicenseService.KeyPurpose), value, out _);
}

/// <summary>فحص دوري لحالة الترخيص على الموقع: عند التشغيل ثم كل 6 ساعات (وكل 15 دقيقة إن تعذر الاتصال).</summary>
public sealed class LicenseGateWorker(IServiceScopeFactory scopes, LicenseGateMonitor monitor, ILogger<LicenseGateWorker> logger) : BackgroundService
{
    private static readonly TimeSpan Regular = TimeSpan.FromHours(6);
    private static readonly TimeSpan Retry = TimeSpan.FromMinutes(15);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!monitor.Enforced) return;
        try
        {
            await Task.Delay(TimeSpan.FromSeconds(10), stoppingToken);
        }
        catch (OperationCanceledException)
        {
            return;
        }

        while (!stoppingToken.IsCancellationRequested)
        {
            var next = Regular;
            try
            {
                await using var scope = scopes.CreateAsyncScope();
                var outcome = await scope.ServiceProvider.GetRequiredService<LocalLicenseService>().RefreshAsync(stoppingToken);
                if (outcome == LicenseRefreshOutcome.Offline || (await monitor.CurrentAsync(stoppingToken)).Blocked) next = Retry;
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception exception)
            {
                logger.LogWarning(exception, "License refresh failed.");
                next = Retry;
            }

            try
            {
                await Task.Delay(next, stoppingToken);
            }
            catch (OperationCanceledException)
            {
                return;
            }
        }
    }
}

public enum LicenseRefreshOutcome
{
    NoLicense,
    Updated,
    Offline,
}

public static class LicenseGateEndpoints
{
    /// <summary>
    /// GET /api/license-gate: حالة البوابة لواجهة الحاسوب (بلا تفاصيل سرية).
    /// والوسيط الذي يرفض كل ما سوى المسارات المسموحة حين يكون الترخيص غير سليم.
    /// </summary>
    public static void UseLicenseGate(this WebApplication app)
    {
        var monitor = app.Services.GetRequiredService<LicenseGateMonitor>();
        app.MapGet("/api/license-gate", async (CancellationToken cancellationToken) =>
        {
            var status = await monitor.CurrentAsync(cancellationToken);
            return Results.Ok(new
            {
                status.State,
                status.Blocked,
                status.Message,
                status.CompanyName,
                status.ExpiresAt,
                legacy = status.State == LicenseGateRules.StateLegacy,
            });
        });

        // «إعادة الفحص» من شاشة الترخيص: يسأل الموقع الآن (الموقع نفسه يحد المحاولات).
        app.MapPost("/api/license-gate/refresh", async (LocalLicenseService licenses, CancellationToken cancellationToken) =>
        {
            if (monitor.Enforced) await licenses.RefreshAsync(cancellationToken);
            var status = await monitor.CurrentAsync(cancellationToken);
            return Results.Ok(new
            {
                status.State,
                status.Blocked,
                status.Message,
                status.CompanyName,
                status.ExpiresAt,
                legacy = status.State == LicenseGateRules.StateLegacy,
            });
        });

        if (!monitor.Enforced) return;

        app.Use(async (context, next) =>
        {
            if (LicenseGateRules.IsAllowedWhenBlocked(context.Request.Path))
            {
                await next();
                return;
            }

            var status = await monitor.CurrentAsync(context.RequestAborted);
            if (!status.Blocked)
            {
                await next();
                return;
            }

            context.Response.StatusCode = StatusCodes.Status403Forbidden;
            await context.Response.WriteAsJsonAsync(new { code = LicenseGateRules.BlockedCode, state = status.State, message = status.Message }, context.RequestAborted);
        });
    }
}
