using System.Collections.Concurrent;
using Microsoft.Data.SqlClient;
using XtraPOS.Api.Membership;
using XtraPOS.Api.Security;
using XtraPOS.Api.Setup;

namespace XtraPOS.Api.Endpoints;

/// <summary>
/// «بطاقة العضوية في المحفظة» (المالك، 18 ديسمبر 2026):
/// /api/membership/card/* صفحة هاتف الزبون على الموقع العام (بلا دخول)،
/// /api/pos/membership-counter/card مسح باركود البطاقة بقارئ الباركود عند نقطة البيع،
/// /api/customers/membership-card-design «تصميم بطاقة العضوية» في الإعدادات (المدير والمشرف).
/// </summary>
public static class MembershipWalletEndpoints
{
    public static void MapMembershipWalletEndpoints(this WebApplication app)
    {
        app.MapGet("/api/membership/card/{token}", ContextAsync);
        app.MapPost("/api/membership/card/{token}", IssueAsync);
        app.MapGet("/api/membership/card-pass/apple", ApplePass);
        app.MapPost("/api/membership/card/{token}/passkey/options", PasskeyCreateOptionsAsync);
        app.MapPost("/api/membership/card/{token}/passkey", PasskeyRegisterAsync);
        app.MapPost("/api/membership/my-card/options", PasskeyOpenOptions);
        app.MapPost("/api/membership/my-card/open", PasskeyOpen);
        app.MapPost("/api/membership/my-card/code", PasskeyCode);
        app.MapGet("/api/membership/card-app.webmanifest", CardApp);
        app.MapPost("/api/pos/membership-counter/card", ScanAsync);
        app.MapGet("/api/customers/membership-card-design", ReadDesignAsync);
        app.MapPut("/api/customers/membership-card-design", SaveDesignAsync);
    }

    private static async Task<IResult> ContextAsync(string token, string? ticket, HttpContext http, MembershipWalletService wallet, CancellationToken cancellationToken)
    {
        var context = await wallet.ContextAsync(token, cancellationToken);
        if (context is null) return Results.Json(new { code = "MEMBERSHIP_REQUEST_NOT_FOUND", message = Arabic("MEMBERSHIP_REQUEST_NOT_FOUND") }, statusCode: StatusCodes.Status404NotFound);
        var saved = wallet.ReadTicket(ticket);
        // معاينة البطاقة قبل إنشائها: التصميم نفسه باسم الزبون إن عُرف.
        var preview = MembershipWalletCardFace.From(saved?.Number ?? "", context.CustomerName ?? saved?.Name ?? "", null, context.ShopName, context.Card, context.Tier ?? saved?.Tier);
        return Results.Ok(new
        {
            kind = context.Kind,
            shopName = context.ShopName,
            customerName = context.CustomerName,
            hasCard = saved is not null,
            google = wallet.GoogleReady,
            apple = wallet.AppleReady,
            card = Face(preview),
        });
    }

    private static async Task<IResult> IssueAsync(string token, IssueBody? body, HttpContext http, MembershipWalletService wallet, CancellationToken cancellationToken)
    {
        var origin = http.Request.Headers.Origin.ToString();
        var own = $"{http.Request.Scheme}://{http.Request.Host}";
        if (!string.IsNullOrWhiteSpace(origin) && !string.Equals(origin, own, StringComparison.OrdinalIgnoreCase))
        {
            return Results.Json(new { code = "MEMBERSHIP_CSRF" }, statusCode: StatusCodes.Status400BadRequest);
        }
        if (!Allow(http.Connection.RemoteIpAddress?.ToString() ?? "", DateTime.UtcNow))
        {
            return Results.Json(new { code = "MEMBERSHIP_CARD_BUSY", message = Arabic("MEMBERSHIP_CARD_BUSY") }, statusCode: StatusCodes.Status429TooManyRequests);
        }
        try
        {
            var issued = await wallet.IssueAsync(token, body?.Name, body?.Phone, body?.Ticket, own, cancellationToken);
            return Results.Ok(new
            {
                kind = issued.Kind,
                delivered = issued.Delivered,
                ticket = issued.Ticket,
                googleUrl = issued.GoogleUrl,
                appleUrl = issued.Apple ? "/api/membership/card-pass/apple?ticket=" + Uri.EscapeDataString(issued.Ticket) : null,
                card = Face(issued.Face),
            });
        }
        catch (MembershipException exception)
        {
            return Results.Json(new { code = exception.Code, message = Arabic(exception.Code) }, statusCode: StatusCodes.Status409Conflict);
        }
    }

    // ---------------------------------------------------------------- البصمة والرمز المتغير

    /// <summary>الموقع كما يراه المتصفح (WebAuthn يربط المفتاح به). null إن جاء الطلب من موقع آخر أو تجاوز الحد.</summary>
    private static string? OwnOrigin(HttpContext http, out IResult? failure)
    {
        var own = $"{http.Request.Scheme}://{http.Request.Host}";
        var origin = http.Request.Headers.Origin.ToString();
        if (!string.IsNullOrWhiteSpace(origin) && !string.Equals(origin, own, StringComparison.OrdinalIgnoreCase))
        {
            failure = Results.Json(new { code = "MEMBERSHIP_CSRF" }, statusCode: StatusCodes.Status400BadRequest);
            return null;
        }
        if (!Allow(http.Connection.RemoteIpAddress?.ToString() ?? "", DateTime.UtcNow))
        {
            failure = Results.Json(new { code = "MEMBERSHIP_CARD_BUSY", message = Arabic("MEMBERSHIP_CARD_BUSY") }, statusCode: StatusCodes.Status429TooManyRequests);
            return null;
        }
        failure = null;
        return own;
    }

    private static IResult Failure(MembershipException exception) =>
        Results.Json(new { code = exception.Code, message = Arabic(exception.Code) }, statusCode: StatusCodes.Status409Conflict);

    private static byte[]? Bytes(string? value)
    {
        if (string.IsNullOrWhiteSpace(value) || value.Length > 8000) return null;
        try
        {
            return Microsoft.AspNetCore.WebUtilities.WebEncoders.Base64UrlDecode(value);
        }
        catch (FormatException)
        {
            return null;
        }
    }

    private static object OpenedBody(MembershipPasskeyOpened opened) => new
    {
        kind = opened.Issued?.Kind,
        delivered = opened.Issued?.Delivered,
        ticket = opened.Ticket,
        session = opened.Session,
        code = opened.Code,
        otp = opened.Otp,
        seconds = opened.Seconds,
        passkey = true,
        card = Face(opened.Face),
    };

    private static async Task<IResult> PasskeyCreateOptionsAsync(string token, IssueBody? body, HttpContext http, MembershipWalletService wallet, CancellationToken cancellationToken)
    {
        if (OwnOrigin(http, out var failure) is not string own) return failure!;
        try
        {
            var challenge = await wallet.PasskeyCreateOptionsAsync(token, body?.Name, body?.Ticket, own, cancellationToken);
            return Results.Ok(new
            {
                state = challenge.State,
                publicKey = new
                {
                    challenge = challenge.Challenge,
                    rp = new { id = challenge.RpId, name = challenge.Title },
                    user = new { id = challenge.UserId, name = challenge.UserName, displayName = challenge.UserName },
                    pubKeyCredParams = new[] { new { type = "public-key", alg = -7 } },
                    authenticatorSelection = new { authenticatorAttachment = "platform", residentKey = "required", requireResidentKey = true, userVerification = "required" },
                    attestation = "none",
                    timeout = 120000,
                },
            });
        }
        catch (MembershipException exception)
        {
            return Failure(exception);
        }
    }

    private static async Task<IResult> PasskeyRegisterAsync(string token, PasskeyBody? body, HttpContext http, MembershipWalletService wallet, CancellationToken cancellationToken)
    {
        if (OwnOrigin(http, out var failure) is not string own) return failure!;
        try
        {
            var opened = await wallet.PasskeyRegisterAsync(token, body?.State, body?.Name, body?.Phone, Bytes(body?.ClientDataJson), Bytes(body?.AttestationObject), own, cancellationToken);
            return Results.Ok(OpenedBody(opened));
        }
        catch (MembershipException exception)
        {
            return Failure(exception);
        }
    }

    private static IResult PasskeyOpenOptions(HttpContext http, MembershipWalletService wallet)
    {
        if (OwnOrigin(http, out var failure) is not string own) return failure!;
        var challenge = wallet.PasskeyOpenOptions(own);
        return Results.Ok(new
        {
            state = challenge.State,
            publicKey = new { challenge = challenge.Challenge, rpId = challenge.RpId, userVerification = "required", timeout = 120000 },
        });
    }

    private static async Task<IResult> PasskeyOpen(PasskeyBody? body, HttpContext http, MembershipWalletService wallet, CancellationToken cancellationToken)
    {
        if (OwnOrigin(http, out var failure) is not string own) return failure!;
        try
        {
            return Results.Ok(OpenedBody(await wallet.PasskeyOpenAsync(body?.State, body?.Id, Bytes(body?.ClientDataJson), Bytes(body?.AuthenticatorData), Bytes(body?.Signature), own, cancellationToken)));
        }
        catch (MembershipException exception)
        {
            return Failure(exception);
        }
    }

    private static IResult PasskeyCode(PasskeyBody? body, HttpContext http, MembershipWalletService wallet)
    {
        if (OwnOrigin(http, out var failure) is null) return failure!;
        var code = wallet.PasskeyNewCode(body?.Session);
        return code is null
            ? Results.Json(new { code = "MEMBERSHIP_PASSKEY_EXPIRED", message = Arabic("MEMBERSHIP_PASSKEY_EXPIRED") }, statusCode: StatusCodes.Status401Unauthorized)
            : Results.Ok(new { code = code.Value.Code, otp = code.Value.Otp, seconds = code.Value.Seconds });
    }

    /// <summary>
    /// «تثبيت العضوية على الشاشة الرئيسية»: أيقونة باسم الشركة (عنوان البطاقة من «تصميم بطاقة العضوية») تفتح
    /// صفحة «بطاقتي» ملء الشاشة. الاسم واللون يأتيان من الصفحة نفسها، فلا حالة على الخادم.
    /// </summary>
    private static IResult CardApp(string? name, string? color)
    {
        var title = MembershipShop.Clean(name) is string clean ? (clean.Length <= 40 ? clean : clean[..40]) : "بطاقة العضوية";
        var theme = MembershipCardDesign.Color(color) ?? MembershipCardDesign.DefaultBackground;
        return Results.Json(new
        {
            id = "/membership/card",
            name = title,
            short_name = title,
            lang = "ar",
            dir = "rtl",
            start_url = "/membership/card",
            scope = "/membership/",
            display = "standalone",
            orientation = "portrait",
            background_color = "#eef4fb",
            theme_color = theme,
            icons = new object[]
            {
                new { src = "/icons/icon-192.png", sizes = "192x192", type = "image/png", purpose = "any" },
                new { src = "/icons/icon-512.png", sizes = "512x512", type = "image/png", purpose = "any" },
                new { src = "/icons/icon-maskable-512.png", sizes = "512x512", type = "image/png", purpose = "maskable" },
            },
        }, contentType: "application/manifest+json");
    }

    private static IResult ApplePass(string? ticket, MembershipWalletService wallet)
    {
        var face = wallet.ReadTicket(ticket);
        if (face is null) return Results.NotFound();
        var pass = wallet.ApplePass(face);
        return pass is null
            ? Results.Json(new { code = "BLOCKED_EXTERNAL_CONFIG" }, statusCode: StatusCodes.Status503ServiceUnavailable)
            : Results.File(pass, AppleWalletPass.ContentType, "membership.pkpass");
    }

    private static async Task<IResult> ScanAsync(ScanBody? body, HttpContext http, AuthService auth, PermissionService permissions, MembershipWalletService wallet, CancellationToken cancellationToken)
    {
        var device = await auth.GetPosDeviceContextAsync(http, cancellationToken);
        var current = await auth.GetCurrentAsync(http, cancellationToken);
        if (device is null || current is null) return Results.Unauthorized();
        if (!await permissions.HasPermissionAsync(current.UserId, PermissionCodes.PosSell, cancellationToken)) return Results.Forbid();
        var agent = http.RequestServices.GetService<BranchAgentWorker>();
        try
        {
            var result = await wallet.ScanAsync(
                device.BusinessId,
                device.BranchId,
                device.StationId,
                body?.Code,
                agent is null ? null : number => agent.ReadWalletCardAsync(number, cancellationToken),
                cancellationToken,
                agent is null ? null : code => agent.RedeemWalletCodeAsync(code, device.BusinessId, cancellationToken),
                body?.Otp == true);
            if (result.Status == "Expired")
            {
                return Results.Json(new { message = "انتهى هذا الرمز أو استُعمل. اطلب من الزبون فتح بطاقته من جديد." }, statusCode: StatusCodes.Status409Conflict);
            }
            if (result.Status == "Invalid" && body?.Otp == true) return Results.Json(new { message = "اكتب الخانات الأربع الظاهرة تحت رمز الزبون." }, statusCode: StatusCodes.Status400BadRequest);
            if (result.Status == "Invalid") return Results.Json(new { message = "هذا ليس رقم بطاقة عضوية." }, statusCode: StatusCodes.Status400BadRequest);
            return Results.Ok(new { status = result.Status, customerId = result.CustomerId, account = result.Account });
        }
        catch (Exception exception) when (exception is MembershipException or SqlException)
        {
            return Results.Json(new { message = "تعذر قراءة بطاقة العضوية الآن." }, statusCode: StatusCodes.Status503ServiceUnavailable);
        }
    }

    private static async Task<IResult> ReadDesignAsync(HttpContext http, AuthService auth, PermissionService permissions, MembershipWalletService wallet, CancellationToken cancellationToken)
    {
        var caller = await ManagerAsync(http, auth, permissions, cancellationToken);
        if (caller.Result is not null) return caller.Result;
        try
        {
            return Results.Ok(DesignBody(await wallet.ReadDesignAsync(caller.Context!.BusinessId, cancellationToken)));
        }
        catch (Exception exception) when (exception is MembershipException or SqlException)
        {
            return Results.Json(new { message = "تعذر قراءة تصميم البطاقة من المركز." }, statusCode: StatusCodes.Status503ServiceUnavailable);
        }
    }

    private static async Task<IResult> SaveDesignAsync(MembershipCardDesign? body, HttpContext http, AuthService auth, PermissionService permissions, MembershipWalletService wallet, CancellationToken cancellationToken)
    {
        var caller = await ManagerAsync(http, auth, permissions, cancellationToken);
        if (caller.Result is not null) return caller.Result;
        if (body is null) return Results.Json(new { message = "الطلب فارغ." }, statusCode: StatusCodes.Status400BadRequest);
        if (!string.IsNullOrWhiteSpace(body.Background) && MembershipCardDesign.Color(body.Background) is null)
        {
            return Results.Json(new { message = "لون الخلفية غير صحيح." }, statusCode: StatusCodes.Status400BadRequest);
        }
        try
        {
            return Results.Ok(DesignBody(await wallet.SaveDesignAsync(caller.Context!.BusinessId, body, caller.Context.DisplayName, cancellationToken)));
        }
        catch (MembershipException exception) when (exception.Code == "MEMBERSHIP_CARD_DESIGN_MIGRATION")
        {
            return Results.Json(new { message = MembershipWalletService.DesignMigrationMissing }, statusCode: StatusCodes.Status409Conflict);
        }
        catch (Exception exception) when (exception is MembershipException or SqlException)
        {
            return Results.Json(new { message = "تعذر حفظ تصميم البطاقة على المركز." }, statusCode: StatusCodes.Status503ServiceUnavailable);
        }
    }

    private static object DesignBody(MembershipCardDesignView view) => new
    {
        design = view.Design,
        shopName = view.ShopName,
        updatedAt = view.UpdatedAtUtc,
        updatedByName = view.UpdatedByName,
        defaults = new { background = MembershipCardDesign.DefaultBackground, subtitle = MembershipCardDesign.DefaultSubtitle, tier = MembershipCardDesign.DefaultTier },
    };

    private static object Face(MembershipWalletCardFace face) => new
    {
        number = face.Number,
        spaced = MembershipWalletCard.Spaced(face.Number),
        name = face.Name,
        title = face.Title,
        subtitle = face.Subtitle,
        address = face.Address,
        background = face.Background,
        tier = face.Tier,
    };

    /// <summary>المدير والمشرف: من يدير الزبائن أو النظام.</summary>
    private static async Task<(IResult? Result, PosDeviceContext? Context)> ManagerAsync(HttpContext http, AuthService auth, PermissionService permissions, CancellationToken cancellationToken)
    {
        var current = await auth.GetCurrentAsync(http, cancellationToken);
        if (current is null || current.MustChangePassword) return (Results.Unauthorized(), null);
        var codes = await permissions.GetPermissionCodesAsync(current.UserId, cancellationToken);
        if (!codes.Contains(PermissionCodes.SystemAdminister) && !codes.Contains(PermissionCodes.CustomersManage)) return (Results.Forbid(), null);
        var context = await auth.GetPosDeviceContextAsync(http, cancellationToken);
        return context is null ? (Results.Unauthorized(), null) : (null, context);
    }

    // إنشاء البطاقات مفتوح بلا دخول: حدّ بسيط لكل عنوان (120 بطاقة كل 10 دقائق، والموقع خلف nginx فقد يرى الجميع بعنوان واحد) يكفي محلاً مزدحماً ويوقف العبث.
    private const int Burst = 120;
    private static readonly TimeSpan Window = TimeSpan.FromMinutes(10);
    private static readonly ConcurrentDictionary<string, (DateTime Start, int Count)> Recent = new();

    public static bool Allow(string address, DateTime utcNow)
    {
        if (Recent.Count > 5000)
        {
            foreach (var old in Recent.Where(item => utcNow - item.Value.Start > Window).Select(item => item.Key).ToArray()) Recent.TryRemove(old, out _);
        }
        var entry = Recent.AddOrUpdate(
            address,
            _ => (utcNow, 1),
            (_, seen) => utcNow - seen.Start > Window ? (utcNow, 1) : (seen.Start, seen.Count + 1));
        return entry.Count <= Burst;
    }

    public static string Arabic(string code) => code switch
    {
        "MEMBERSHIP_REQUEST_NOT_FOUND" => "الرمز غير معروف. امسح الرمز الظاهر على شاشة المحل مرة أخرى.",
        "MEMBERSHIP_QR_EXPIRED" => "انتهت صلاحية الرمز. اطلب من البائع رمزاً جديداً.",
        "MEMBERSHIP_CARD_NAME" => "اكتب اسمك (حرفان على الأقل).",
        "MEMBERSHIP_CARD_PHONE" => "رقم الجوال غير صحيح.",
        "MEMBERSHIP_CARD_BUSY" => "محاولات كثيرة. حاول بعد قليل.",
        "MEMBERSHIP_CARD_USED" => "أُنشئت بطاقة هذا الزبون من هذا الرمز. لبطاقة أخرى اطلب من البائع إدخال رقمك من جديد.",
        "MEMBERSHIP_PASSKEY_EXPIRED" => "انتهت المهلة. حاول مرة أخرى.",
        "MEMBERSHIP_PASSKEY_INVALID" => "لم يكتمل التحقق بالبصمة. حاول مرة أخرى.",
        "MEMBERSHIP_PASSKEY_UNKNOWN" => "لا توجد بطاقة لهذه البصمة. اطلب من البائع رمز العضوية.",
        _ => "تعذر إنشاء البطاقة الآن. حاول بعد قليل.",
    };

    private sealed class IssueBody
    {
        public string? Name { get; set; }
        public string? Phone { get; set; }
        public string? Ticket { get; set; }
    }

    private sealed class PasskeyBody
    {
        public string? State { get; set; }
        public string? Session { get; set; }
        public string? Name { get; set; }
        public string? Phone { get; set; }
        public string? Id { get; set; }
        [System.Text.Json.Serialization.JsonPropertyName("clientDataJSON")]
        public string? ClientDataJson { get; set; }
        public string? AttestationObject { get; set; }
        public string? AuthenticatorData { get; set; }
        public string? Signature { get; set; }
    }

    private sealed class ScanBody
    {
        public string? Code { get; set; }
        public bool? Otp { get; set; }
    }
}
