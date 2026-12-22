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
        app.MapPost("/api/membership/my-card/deliver", PasskeyDeliver);
        app.MapPost("/api/membership/card/{token}/password", PasswordRegisterAsync);
        app.MapPost("/api/membership/my-card/password", PasswordOpenAsync);
        app.MapGet("/api/membership/card-app.webmanifest", CardApp);
        app.MapGet("/api/membership/card-icon/{business:guid}/{size:int}", CardIcon);
        app.MapGet("/api/membership/upgrade", UpgradeOfferAsync);
        app.MapPost("/api/membership/upgrade/options", UpgradeOptionsAsync);
        app.MapPost("/api/membership/upgrade/passkey", UpgradeRegisterAsync);
        app.MapPut("/api/customers/membership-card-icon", SaveIconAsync);
        app.MapDelete("/api/customers/membership-card-icon", DeleteIconAsync);
        app.MapPost("/api/pos/membership-counter/card", ScanAsync);
        app.MapGet("/api/customers/membership-card-design", ReadDesignAsync);
        app.MapPut("/api/customers/membership-card-design", SaveDesignAsync);
    }

    private static async Task<IResult> ContextAsync(string token, string? ticket, string? s, HttpContext http, MembershipWalletService wallet, CancellationToken cancellationToken)
    {
        var context = await wallet.ContextAsync(token, cancellationToken);
        if (context is null) return Results.Json(new { code = "MEMBERSHIP_REQUEST_NOT_FOUND", message = Arabic("MEMBERSHIP_REQUEST_NOT_FOUND") }, statusCode: StatusCodes.Status404NotFound);
        // رمز شاشة الزبون بختم قديم (صورة أو رابط محفوظ): يُعامل كرمز منتهٍ، فيمسح الزبون الرمز الظاهر الآن.
        if (!wallet.StampOk(context, token, s)) return Results.Ok(new { kind = "Expired", stale = true });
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
            var issued = await wallet.IssueAsync(token, body?.Name, body?.Phone, body?.Ticket, own, cancellationToken, stamp: body?.Stamp);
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
        business = opened.BusinessId,
        icon = opened.IconVersion,
        offlineKey = opened.OfflineKey,
        passwordId = opened.PasswordId,
    };

    // ---------------------------------------------------------------- ترقية أعضاء Google/Apple القدامى

    private static MembershipRememberedIdentity? Remembered(HttpContext http)
    {
        http.Request.Cookies.TryGetValue(MembershipRememberCookie.Name, out var cookie);
        return MembershipRememberCookie.Unprotect(http.RequestServices.GetRequiredService<Microsoft.AspNetCore.DataProtection.IDataProtectionProvider>(), cookie);
    }

    /// <summary>صفحة التحقق على هاتف عضو قديم تسأل بعد ✓: هل أعرض «فعّل البصمة وثبّت بطاقتك»؟</summary>
    private static async Task<IResult> UpgradeOfferAsync(HttpContext http, MembershipWalletService wallet, CancellationToken cancellationToken)
    {
        var offer = await wallet.UpgradeOfferAsync(Remembered(http), cancellationToken);
        return offer is null ? Results.Ok(new { offer = false }) : Results.Ok(new { offer = true, card = Face(offer.Preview) });
    }

    private static async Task<IResult> UpgradeOptionsAsync(HttpContext http, MembershipWalletService wallet, CancellationToken cancellationToken)
    {
        if (OwnOrigin(http, out var failure) is not string own) return failure!;
        try
        {
            return Results.Ok(CreateOptions(await wallet.UpgradeCreateOptionsAsync(Remembered(http), own, cancellationToken)));
        }
        catch (MembershipException exception)
        {
            return Failure(exception);
        }
    }

    private static async Task<IResult> UpgradeRegisterAsync(PasskeyBody? body, HttpContext http, MembershipWalletService wallet, CancellationToken cancellationToken)
    {
        if (OwnOrigin(http, out var failure) is not string own) return failure!;
        try
        {
            return Results.Ok(OpenedBody(await wallet.UpgradeRegisterAsync(Remembered(http), body?.State, Bytes(body?.ClientDataJson), Bytes(body?.AttestationObject), own, cancellationToken)));
        }
        catch (MembershipException exception)
        {
            return Failure(exception);
        }
    }

    private static object CreateOptions(MembershipPasskeyChallenge challenge) => new
    {
        state = challenge.State,
        publicKey = new
        {
            challenge = challenge.Challenge,
            rp = new { id = challenge.RpId, name = challenge.Title },
            user = new { id = challenge.UserId, name = challenge.UserName, displayName = challenge.UserName },
            pubKeyCredParams = new[] { new { type = "public-key", alg = -7 } },
            authenticatorSelection = new { authenticatorAttachment = "platform", residentKey = "required", requireResidentKey = true, userVerification = "required" },
            excludeCredentials = challenge.Known.Select(id => new { type = "public-key", id }).ToArray(),
            attestation = "none",
            timeout = 120000,
        },
    };

    private static async Task<IResult> PasskeyCreateOptionsAsync(string token, IssueBody? body, HttpContext http, MembershipWalletService wallet, CancellationToken cancellationToken)
    {
        if (OwnOrigin(http, out var failure) is not string own) return failure!;
        try
        {
            return Results.Ok(CreateOptions(await wallet.PasskeyCreateOptionsAsync(token, body?.Name, body?.Ticket, own, cancellationToken, body?.Stamp, body?.Another == true)));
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
            var opened = await wallet.PasskeyRegisterAsync(token, body?.State, body?.Name, body?.Phone, Bytes(body?.ClientDataJson), Bytes(body?.AttestationObject), own, cancellationToken, Remembered(http));
            return Results.Ok(OpenedBody(opened));
        }
        catch (MembershipException exception)
        {
            return Failure(exception);
        }
    }

    private static async Task<IResult> PasswordRegisterAsync(string token, IssueBody? body, HttpContext http, MembershipWalletService wallet, CancellationToken cancellationToken)
    {
        if (OwnOrigin(http, out var failure) is not string own) return failure!;
        try
        {
            return Results.Ok(OpenedBody(await wallet.PasswordRegisterAsync(token, body?.Name, body?.Phone, body?.Ticket, body?.Password, own, cancellationToken, body?.Stamp, Remembered(http))));
        }
        catch (MembershipException exception)
        {
            return Failure(exception);
        }
    }

    private static async Task<IResult> PasswordOpenAsync(PasskeyBody? body, HttpContext http, MembershipWalletService wallet, CancellationToken cancellationToken)
    {
        if (OwnOrigin(http, out var failure) is null) return failure!;
        try
        {
            return Results.Ok(OpenedBody(await wallet.PasswordOpenAsync(body?.Id, body?.Password, cancellationToken, body?.Token, body?.Stamp)));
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
            return Results.Ok(OpenedBody(await wallet.PasskeyOpenAsync(body?.State, body?.Id, Bytes(body?.ClientDataJson), Bytes(body?.AuthenticatorData), Bytes(body?.Signature), own, cancellationToken, body?.Token, body?.Stamp)));
        }
        catch (MembershipException exception)
        {
            return Failure(exception);
        }
    }

    private static async Task<IResult> PasskeyDeliver(PasskeyBody? body, HttpContext http, MembershipWalletService wallet, CancellationToken cancellationToken)
    {
        if (OwnOrigin(http, out var failure) is null) return failure!;
        var delivered = await wallet.PasskeyDeliverAsync(body?.Session, body?.Token, body?.Stamp, cancellationToken);
        return delivered is null
            ? Results.Json(new { code = "MEMBERSHIP_PASSKEY_EXPIRED", message = Arabic("MEMBERSHIP_PASSKEY_EXPIRED") }, statusCode: StatusCodes.Status401Unauthorized)
            : Results.Ok(new { delivered });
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
    private static async Task<IResult> CardApp(string? name, string? color, Guid? business, string? token, MembershipWalletService wallet, CancellationToken cancellationToken)
    {
        // Safari على iPhone يقرأ ملف التثبيت عند تحميل الصفحة فقط: index.html يطلبه برمز الصفحة، فيأتي الاسم واللون من تصميم البطاقة هنا.
        if (string.IsNullOrWhiteSpace(name) && !string.IsNullOrWhiteSpace(token))
        {
            var context = await wallet.ContextAsync(token, cancellationToken);
            if (context is not null)
            {
                name = MembershipShop.Clean(context.Card?.Title) ?? MembershipShop.Clean(context.ShopName);
                color ??= context.Card?.Background;
                business ??= context.BusinessId;
            }
        }
        var title = MembershipShop.Clean(name) is string clean ? (clean.Length <= 40 ? clean : clean[..40]) : "بطاقة العضوية";
        var theme = MembershipCardDesign.Color(color) ?? MembershipCardDesign.DefaultBackground;
        // أيقونة الشركة المرفوعة في «تصميم بطاقة العضوية»، وإلا أيقونة VellPOS.
        var own = await wallet.PublicIconVersionAsync(business, cancellationToken);
        var icons = own is null
            ? new object[]
            {
                new { src = "/icons/icon-192.png", sizes = "192x192", type = "image/png", purpose = "any" },
                new { src = "/icons/icon-512.png", sizes = "512x512", type = "image/png", purpose = "any" },
                new { src = "/icons/icon-maskable-512.png", sizes = "512x512", type = "image/png", purpose = "maskable" },
            }
            : new object[]
            {
                new { src = $"/api/membership/card-icon/{business:D}/192?v={own}", sizes = "192x192", type = "image/png", purpose = "any" },
                new { src = $"/api/membership/card-icon/{business:D}/512?v={own}", sizes = "512x512", type = "image/png", purpose = "any" },
            };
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
            icons,
        }, contentType: "application/manifest+json");
    }

    private static async Task<IResult> CardIcon(Guid business, int size, HttpContext http, MembershipWalletService wallet, CancellationToken cancellationToken)
    {
        var png = await wallet.PublicIconAsync(business, size == 192 ? 192 : 512, cancellationToken);
        if (png is null) return Results.Redirect(size == 192 ? "/icons/icon-192.png" : "/icons/icon-512.png");
        http.Response.Headers.CacheControl = "public, max-age=86400";
        return Results.File(png, "image/png");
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
                body?.Otp == true,
                // النقطة التابعة تمسح على الموقع نفسه: سجلّ الرموز المستعملة هنا هو سجلّ الموقع، فلا سؤال ثانٍ يرفض الرمز.
                agent is null || XtraPOS.Api.CentralHost.CentralFollowerRoute.Current is not null ? null : code => agent.BurnWalletCodeAsync(code, device.BusinessId, cancellationToken));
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
            return Results.Ok(DesignBody(await wallet.ReadDesignAsync(caller.Context!.BusinessId, cancellationToken, counts: true)));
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

    private static Task<IResult> DeleteIconAsync(HttpContext http, AuthService auth, PermissionService permissions, MembershipWalletService wallet, CancellationToken cancellationToken) =>
        SaveIconAsync(null, http, auth, permissions, wallet, cancellationToken);

    /// <summary>رفع أيقونة الشركة: الشاشة تصغّر الصورة إلى PNG مربع 192 و512 وترسلهما.</summary>
    private static async Task<IResult> SaveIconAsync(IconBody? body, HttpContext http, AuthService auth, PermissionService permissions, MembershipWalletService wallet, CancellationToken cancellationToken)
    {
        var caller = await ManagerAsync(http, auth, permissions, cancellationToken);
        if (caller.Result is not null) return caller.Result;
        MembershipCardIcon? icon = null;
        if (body is not null)
        {
            try
            {
                icon = MembershipCardIcon.From(Convert.FromBase64String(body.Png192 ?? ""), Convert.FromBase64String(body.Png512 ?? ""));
            }
            catch (FormatException)
            {
                icon = null;
            }
            if (icon is null) return Results.Json(new { message = "صورة الأيقونة غير صالحة. اختر صورة أخرى." }, statusCode: StatusCodes.Status400BadRequest);
        }
        try
        {
            return Results.Ok(DesignBody(await wallet.SaveIconAsync(caller.Context!.BusinessId, icon, caller.Context.DisplayName, cancellationToken)));
        }
        catch (MembershipException exception) when (exception.Code == "MEMBERSHIP_CARD_DESIGN_MIGRATION")
        {
            return Results.Json(new { message = MembershipWalletService.DesignMigrationMissing }, statusCode: StatusCodes.Status409Conflict);
        }
        catch (Exception exception) when (exception is MembershipException or SqlException)
        {
            return Results.Json(new { message = "تعذر حفظ الأيقونة على المركز." }, statusCode: StatusCodes.Status503ServiceUnavailable);
        }
    }

    private sealed class IconBody
    {
        public string? Png192 { get; set; }
        public string? Png512 { get; set; }
    }

    private static object DesignBody(MembershipCardDesignView view) => new
    {
        icon = view.Icon192 is null ? null : "data:image/png;base64," + Convert.ToBase64String(view.Icon192),
        legacyMembers = view.LegacyMembers,
        legacyConverted = view.LegacyConverted,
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
        "MEMBERSHIP_CARD_PHONE" => "رقم الجوال غير صحيح.",
        "MEMBERSHIP_CARD_BUSY" => "محاولات كثيرة. حاول بعد قليل.",
        "MEMBERSHIP_CARD_USED" => "أُنشئت بطاقة هذا الزبون من هذا الرمز. لبطاقة أخرى اطلب من البائع إدخال رقمك من جديد.",
        "MEMBERSHIP_PASSKEY_EXPIRED" => "انتهت المهلة. حاول مرة أخرى.",
        "MEMBERSHIP_PASSKEY_INVALID" => "لم يكتمل التحقق بالبصمة. حاول مرة أخرى.",
        "MEMBERSHIP_UPGRADE_UNAVAILABLE" => "لتفعيل البصمة امسح رمز العضوية عند البائع أولاً.",
        "MEMBERSHIP_PASSWORD_WEAK" => "اكتب كلمة سر من 4 خانات على الأقل.",
        "MEMBERSHIP_PASSWORD_WRONG" => "كلمة السر غير صحيحة.",
        "MEMBERSHIP_PASSWORD_LOCKED" => "محاولات خاطئة كثيرة. حاول بعد ربع ساعة.",
        "MEMBERSHIP_PASSKEY_UNKNOWN" => "لا توجد بطاقة لهذه البصمة. اطلب من البائع رمز العضوية.",
        _ => "تعذر إنشاء البطاقة الآن. حاول بعد قليل.",
    };

    private sealed class IssueBody
    {
        public string? Name { get; set; }
        public string? Phone { get; set; }
        public string? Ticket { get; set; }
        public string? Stamp { get; set; }
        public string? Password { get; set; }
        /// <summary>«تفعيل بطاقة جديدة» على هاتف له بطاقة: طلبها الزبون صراحة.</summary>
        public bool? Another { get; set; }
    }

    private sealed class PasskeyBody
    {
        public string? Password { get; set; }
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
        /// <summary>رمز النقطة الذي مسحه العضو من شاشة الزبون: بطاقته تصل ذلك الكاشير.</summary>
        public string? Token { get; set; }
        public string? Stamp { get; set; }
    }

    private sealed class ScanBody
    {
        public string? Code { get; set; }
        public bool? Otp { get; set; }
    }
}
