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
                cancellationToken);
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
        _ => "تعذر إنشاء البطاقة الآن. حاول بعد قليل.",
    };

    private sealed class IssueBody
    {
        public string? Name { get; set; }
        public string? Phone { get; set; }
        public string? Ticket { get; set; }
    }

    private sealed class ScanBody
    {
        public string? Code { get; set; }
    }
}
