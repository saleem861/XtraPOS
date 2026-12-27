using Microsoft.Data.SqlClient;
using XtraPOS.Api.Customers;
using XtraPOS.Api.Membership;
using XtraPOS.Api.Setup;

namespace XtraPOS.Api.Endpoints;

public static class BranchAgentEndpoints
{
    public static void MapBranchAgentEndpoints(this WebApplication app)
    {
        app.MapPost("/api/setup/branch-agents/pairing-codes", IssuePairingCode);
        app.MapGet("/api/setup/branch-agents", ListComputers);
        app.MapPost("/api/branch-agent/pair", Pair);
        app.MapPost("/api/branch-agent/heartbeat", Heartbeat);
        app.MapGet("/api/branch-agent/jobs", ClaimJob);
        app.MapPost("/api/branch-agent/jobs/{id:guid}/events", Report);
        app.MapPost("/api/branch-agent/membership/enrollment", PublishEnrollment);
        app.MapGet("/api/branch-agent/membership/enrollment/{token}", ReadPublishedEnrollment);
        app.MapPost("/api/branch-agent/membership/counter", PublishCounter);
        app.MapGet("/api/branch-agent/membership/counter/{token}", ReadPublishedCounter);
        app.MapPost("/api/branch-agent/membership/counter/{token}/consume", ConsumePublishedCounter);
        app.MapGet("/api/branch-agent/membership/card/{number}", ReadWalletCard);
        app.MapPost("/api/branch-agent/membership/card-code/{code}", RedeemWalletCode);
        app.MapPost("/api/branch-agent/membership/card-icon", PublishCardIcon);
        app.MapPost("/api/branch-agent/membership/member", PublishMember);
        app.MapGet("/api/branch-agent/membership/whatsapp", ReadWhatsAppAvailability);
        app.MapPost("/api/branch-agent/membership/whatsapp", StartWhatsAppCode);
        app.MapGet("/api/branch-agent/membership/whatsapp/{id:guid}", ReadWhatsAppCode);
        app.MapGet("/api/branch-agent/membership/whatsapp/inbox", ReadWhatsAppInbox);
        app.MapPost("/api/branch-agent/membership/whatsapp/inbox/read", MarkWhatsAppInboxRead);
        app.MapPost("/api/branch-agent/membership/whatsapp/inbox/reply", ReplyWhatsAppInbox);
    }

    private static IResult IssuePairingCode(HttpContext http, BranchAgentRegistry registry, IHostEnvironment environment)
    {
        if (!AllowWizard(http, environment, out var failure))
        {
            return failure!;
        }

        var (code, expiresAt) = registry.IssuePairingCode(DateTimeOffset.UtcNow);
        return Results.Ok(new { code, expiresAt });
    }

    private static IResult ListComputers(HttpContext http, BranchAgentRegistry registry, IHostEnvironment environment)
    {
        if (!AllowWizard(http, environment, out var failure))
        {
            return failure!;
        }

        return Results.Ok(new { computers = registry.List(DateTimeOffset.UtcNow) });
    }

    private static IResult Pair(BranchAgentPairRequest? request, BranchAgentRegistry registry)
    {
        try
        {
            var (agentId, token) = registry.Pair(request?.Code, request?.MachineName, request?.Instances, DateTimeOffset.UtcNow);
            return Results.Ok(new { agentId, token });
        }
        catch (BranchAgentRejectedException exception)
        {
            return Results.BadRequest(new { message = exception.Message });
        }
    }

    private static IResult Heartbeat(HttpContext http, BranchAgentHeartbeatRequest? request, BranchAgentRegistry registry)
    {
        try
        {
            registry.Heartbeat(ReadBearer(http), request?.Instances, DateTimeOffset.UtcNow);
            return Results.NoContent();
        }
        catch (BranchAgentRejectedException exception)
        {
            return Results.Json(new { message = exception.Message }, statusCode: StatusCodes.Status401Unauthorized);
        }
    }

    private static IResult ClaimJob(HttpContext http, BranchAgentRegistry registry)
    {
        try
        {
            var job = registry.Claim(ReadBearer(http), DateTimeOffset.UtcNow);
            return job is null ? Results.NoContent() : Results.Ok(job);
        }
        catch (BranchAgentRejectedException exception)
        {
            return Results.Json(new { message = exception.Message }, statusCode: StatusCodes.Status401Unauthorized);
        }
    }

    private static IResult Report(Guid id, HttpContext http, BranchAgentEventRequest? request, BranchAgentRegistry registry)
    {
        try
        {
            registry.Report(
                ReadBearer(http),
                id,
                request?.Nonce,
                new BranchAgentProgress(
                    request?.Type ?? "",
                    request?.Step,
                    request?.State,
                    request?.Message,
                    request?.RemoteAgent == true,
                    request?.Type == "completed" ? BranchAgentLicenseOutcome.Sanitize(request.License) : null),
                DateTimeOffset.UtcNow);
            return Results.NoContent();
        }
        catch (BranchAgentRejectedException exception)
        {
            return Results.BadRequest(new { message = exception.Message });
        }
    }

    private static async Task<IResult> PublishEnrollment(HttpContext http, SharedEnrollmentPublish? request, BranchAgentRegistry registry, MembershipService membership, CancellationToken cancellationToken)
    {
        if (!Authorize(http, registry, out var failure)) return failure!;
        if (request is null) return Results.BadRequest(new { message = "طلب التسجيل غير مكتمل." });
        try
        {
            await membership.SaveSharedEnrollmentAsync(request, cancellationToken);
            return Results.NoContent();
        }
        catch (MembershipException exception)
        {
            var status = exception.Code switch
            {
                "MEMBERSHIP_QR_EXPIRED" => StatusCodes.Status409Conflict,
                "MEMBERSHIP_SERVER_UNAVAILABLE" => StatusCodes.Status503ServiceUnavailable,
                _ => StatusCodes.Status400BadRequest,
            };
            return Results.Json(new { code = exception.Code }, statusCode: status);
        }
        catch (SqlException exception)
        {
            return Results.Json(new { code = "MEMBERSHIP_SQL_" + exception.Number }, statusCode: StatusCodes.Status503ServiceUnavailable);
        }
    }

    private static async Task<IResult> ReadPublishedEnrollment(string token, HttpContext http, BranchAgentRegistry registry, MembershipService membership, CancellationToken cancellationToken)
    {
        if (!Authorize(http, registry, out var failure)) return failure!;
        try
        {
            var view = await membership.ReadSharedEnrollmentAsync(token, cancellationToken);
            return view is null ? Results.NotFound() : Results.Ok(view);
        }
        catch (MembershipException exception)
        {
            return Results.Json(new { code = exception.Code }, statusCode: StatusCodes.Status503ServiceUnavailable);
        }
    }

    private static IResult PublishCounter(HttpContext http, SharedCounterPublish? request, BranchAgentRegistry registry, MembershipRelay relay, MembershipCodeSecrets secrets, MembershipCardIconStore icons)
    {
        if (!Authorize(http, registry, out var failure)) return failure!;
        if (request?.Token is not string token || !MembershipLinks.IsEnrollmentToken(token))
        {
            return Results.BadRequest(new { message = "رمز الكاونتر غير مكتمل." });
        }

        relay.TouchCounter(token, DateTime.UtcNow, request.ShopName, request.BranchName, request.Card, request.Customer, request.BusinessId, request.Stamps);
        if (request.BusinessId is not Guid business || business == Guid.Empty) return Results.NoContent();
        // IconVersion يرسله البرنامج الذي يعرف الرمز الموقّع والأيقونة؛ النسخ الأقدم لا ترسله.
        secrets.MarkBranch(business, request.IconVersion is not null, DateTime.UtcNow);
        if (request.IconVersion is null) return Results.NoContent();
        var needIcon = false;
        if (request.IconVersion.Length == 0)
        {
            if (icons.Version(business) is not null) icons.Save(business, null);
        }
        else
        {
            needIcon = icons.Version(business) != request.IconVersion;
        }
        var secret = secrets.GetOrCreate(business)!;
        // الختم بساعة الموقع وحده: فرق ساعة جهاز الفرع لا يُبطله.
        return Results.Ok(new SharedCounterPublished(Convert.ToBase64String(secret), needIcon, request.Stamps == true ? MembershipCounterStamp.Create(secret, token, DateTime.UtcNow) : null));
    }

    private static IResult PublishCardIcon(HttpContext http, SharedCardIconPublish? request, BranchAgentRegistry registry, MembershipCardIconStore icons)
    {
        if (!Authorize(http, registry, out var failure)) return failure!;
        if (request is null || request.BusinessId == Guid.Empty) return Results.BadRequest();
        try
        {
            var icon = MembershipCardIcon.From(Convert.FromBase64String(request.Png192 ?? ""), Convert.FromBase64String(request.Png512 ?? ""));
            if (icon is null) return Results.BadRequest();
            icons.Save(request.BusinessId, icon);
            return Results.NoContent();
        }
        catch (FormatException)
        {
            return Results.BadRequest();
        }
    }

    /// <summary>جهاز الفرع تحقق من عضو بحسابه القديم: الموقع يعرض عليه تفعيل البصمة وتثبيت بطاقته.</summary>
    private static IResult PublishMember(HttpContext http, MembershipMemberFace? request, BranchAgentRegistry registry, MembershipUpgrades upgrades, MembershipPasskeyStore passkeys)
    {
        if (!Authorize(http, registry, out var failure)) return failure!;
        if (request is null) return Results.BadRequest();
        upgrades.Remember(request with { HasCard = request.HasCard || passkeys.HasUpgrade(request.Provider, request.Subject) }, DateTime.UtcNow);
        return Results.NoContent();
    }

    /// <summary>البائع مسح الرمز المتغير من هاتف الزبون: الموقع يعيد رقم البطاقة ويلغي الرمز (مسح واحد).</summary>
    private static IResult RedeemWalletCode(string code, Guid? business, HttpContext http, BranchAgentRegistry registry, MembershipRelay relay, MembershipPasskeyStore passkeys, MembershipCodeSecrets secrets)
    {
        if (!Authorize(http, registry, out var failure)) return failure!;
        string? number;
        if (code.Length == MembershipSignedCode.Length)
        {
            // الرمز الموقّع: جهاز الفرع تحقق من توقيعه بنفسه، ويسأل هنا فقط حتى لا يُمسح الرمز نفسه عند جهازين.
            var now = DateTime.UtcNow;
            var read = MembershipSignedCode.Read(code, secrets.Find(business));
            if (read is null)
            {
                // رمز ولّده هاتف الزبون بلا إنترنت: وقته من ساعة الهاتف، فتُقبل 5 دقائق في الاتجاهين.
                read = MembershipSignedCode.ReadOffline(code, secrets.Find(business));
                if (read is null || (now - read.Value.IssuedAtUtc).Duration() > MembershipSignedCode.OfflineWindow) return Results.NotFound();
            }
            else if (now - read.Value.IssuedAtUtc > MembershipLiveCode.Lifetime + TimeSpan.FromSeconds(15) || read.Value.IssuedAtUtc - now > TimeSpan.FromSeconds(15)) return Results.NotFound();
            if (!secrets.Use(code, now)) return Results.NotFound();
            number = read.Value.Number;
        }
        else
        {
            // 4 خانات = «إدخال OTP» (لبطاقات شركة الفرع فقط)، و16 رقماً = الرمز الممسوح.
            number = code.Length == 4 ? passkeys.RedeemShort(code, business ?? Guid.Empty, DateTime.UtcNow) : passkeys.Redeem(code, DateTime.UtcNow);
        }
        if (number is null) return Results.NotFound();
        return Results.Ok(passkeys.CardInfo(number) ?? relay.ReadCard(number) ?? new MembershipWalletCardInfo(number, null, null));
    }

    private static IResult ReadWalletCard(string number, HttpContext http, BranchAgentRegistry registry, MembershipRelay relay)
    {
        if (!Authorize(http, registry, out var failure)) return failure!;
        var card = http.RequestServices.GetRequiredService<MembershipPasskeyStore>().CardInfo(number) ?? relay.ReadCard(number);
        return card is null ? Results.NotFound() : Results.Ok(card);
    }

    private static IResult ReadPublishedCounter(string token, HttpContext http, BranchAgentRegistry registry, MembershipRelay relay)
    {
        if (!Authorize(http, registry, out var failure)) return failure!;
        var view = relay.ReadCounter(token, DateTime.UtcNow);
        if (view is null) return Results.NotFound();
        var waiting = http.RequestServices.GetRequiredService<MembershipUpgrades>().Take(relay.CounterBusiness(token));
        return Results.Ok(waiting.Count == 0 ? view : view with { Upgrades = waiting });
    }

    private static IResult ConsumePublishedCounter(string token, HttpContext http, BranchAgentRegistry registry, MembershipRelay relay)
    {
        if (!Authorize(http, registry, out var failure)) return failure!;
        relay.ClearCounterResult(token, DateTime.UtcNow);
        return Results.NoContent();
    }

    private static IResult ReadWhatsAppAvailability(HttpContext http, BranchAgentRegistry registry, IConfiguration configuration)
    {
        if (!Authorize(http, registry, out var failure)) return failure!;
        return WhatsAppInboundOptions.Read(configuration).Available ? Results.NoContent() : Results.NotFound();
    }

    private static IResult StartWhatsAppCode(HttpContext http, SharedWhatsAppStart? request, BranchAgentRegistry registry, IConfiguration configuration, WhatsAppCodeStore codes)
    {
        if (!Authorize(http, registry, out var failure)) return failure!;
        if (request is null || request.BusinessId == Guid.Empty) return Results.BadRequest();
        var options = WhatsAppInboundOptions.Read(configuration);
        if (!options.Available) return Results.NotFound();
        return codes.Start(request.BusinessId, options.BusinessNumber!, DateTime.UtcNow) is { } started
            ? Results.Ok(started)
            : Results.StatusCode(StatusCodes.Status429TooManyRequests);
    }

    private static async Task<IResult> ReadWhatsAppCode(Guid id, Guid business, int? wait, HttpContext http, BranchAgentRegistry registry, WhatsAppCodeStore codes)
    {
        if (!Authorize(http, registry, out var failure)) return failure!;
        var seconds = Math.Clamp(wait ?? 0, 0, WhatsAppCodeStore.MaxWaitSeconds);
        return await codes.WaitAsync(id, business, TimeSpan.FromSeconds(seconds), http.RequestAborted) is { } view ? Results.Ok(view) : Results.NotFound();
    }

    private static async Task<IResult> ReplyWhatsAppInbox(XtraPOS.Api.Platform.WhatsAppInboxReplyRequest? request, HttpContext http, BranchAgentRegistry registry, XtraPOS.Api.Platform.WhatsAppInbox inbox, XtraPOS.Api.Platform.WhatsAppReplySender sender, CancellationToken cancellationToken)
    {
        if (!Authorize(http, registry, out var failure)) return failure!;
        if (!inbox.IsConfigured) return Results.NotFound();
        if (request?.InboxId is not > 0) return Results.BadRequest();
        try
        {
            return Results.Ok(await sender.SendAsync(request.InboxId.Value, request.Text, request.SentBy, cancellationToken));
        }
        catch (XtraPOS.Api.Platform.PlatformException)
        {
            return Results.StatusCode(StatusCodes.Status503ServiceUnavailable);
        }
    }

    private static async Task<IResult> ReadWhatsAppInbox(int? take, HttpContext http, BranchAgentRegistry registry, XtraPOS.Api.Platform.WhatsAppInbox inbox, XtraPOS.Api.Platform.WhatsAppReplySender sender, CancellationToken cancellationToken)
    {
        if (!Authorize(http, registry, out var failure)) return failure!;
        if (!inbox.IsConfigured) return Results.NotFound();
        try
        {
            return Results.Ok(await inbox.ListAsync(take ?? 200, cancellationToken) with { CanReply = sender.IsConfigured });
        }
        catch (XtraPOS.Api.Platform.PlatformException)
        {
            return Results.StatusCode(StatusCodes.Status503ServiceUnavailable);
        }
    }

    private static async Task<IResult> MarkWhatsAppInboxRead(XtraPOS.Api.Platform.WhatsAppInboxReadRequest? request, HttpContext http, BranchAgentRegistry registry, XtraPOS.Api.Platform.WhatsAppInbox inbox, CancellationToken cancellationToken)
    {
        if (!Authorize(http, registry, out var failure)) return failure!;
        if (!inbox.IsConfigured) return Results.NotFound();
        if (request?.UpTo is not > 0) return Results.BadRequest();
        try
        {
            await inbox.MarkReadAsync(request.UpTo.Value, cancellationToken);
            return Results.NoContent();
        }
        catch (XtraPOS.Api.Platform.PlatformException)
        {
            return Results.StatusCode(StatusCodes.Status503ServiceUnavailable);
        }
    }

    private static bool Authorize(HttpContext http, BranchAgentRegistry registry, out IResult? failure)
    {
        // الموقع يستدعي مسارات العضوية لنفسه عن نقطة تابعة (SiteLoopback): سرّ داخلي، ولمسارات العضوية وحدها.
        if (http.Request.Path.StartsWithSegments("/api/branch-agent/membership", StringComparison.OrdinalIgnoreCase)
            && http.RequestServices.GetService<SiteLoopback>()?.Accepts(ReadBearer(http)) == true)
        {
            failure = null;
            return true;
        }

        try
        {
            registry.Authorize(ReadBearer(http), DateTimeOffset.UtcNow);
            failure = null;
            return true;
        }
        catch (BranchAgentRejectedException exception)
        {
            failure = Results.Json(new { message = exception.Message }, statusCode: StatusCodes.Status401Unauthorized);
            return false;
        }
    }

    private static bool AllowWizard(HttpContext http, IHostEnvironment environment, out IResult? failure)
    {
        if (!InstallationState.IsConfigured(environment.ContentRootPath) || http.User.Identity?.IsAuthenticated == true)
        {
            failure = null;
            return true;
        }

        failure = Results.Json(new { message = "يلزم دخول مدير معتمد لربط جهاز الفرع." }, statusCode: StatusCodes.Status401Unauthorized);
        return false;
    }

    private static string? ReadBearer(HttpContext http)
    {
        var header = http.Request.Headers.Authorization.ToString();
        const string prefix = "Bearer ";
        return header.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) ? header[prefix.Length..].Trim() : null;
    }
}

public sealed class BranchAgentPairRequest
{
    public string? Code { get; set; }
    public string? MachineName { get; set; }
    public string[]? Instances { get; set; }
}

public sealed class BranchAgentHeartbeatRequest
{
    public string[]? Instances { get; set; }
}

public sealed class BranchAgentEventRequest
{
    public string? Nonce { get; set; }
    public string? Type { get; set; }
    public string? Step { get; set; }
    public string? State { get; set; }
    public string? Message { get; set; }
    public bool? RemoteAgent { get; set; }
    public BranchAgentLicenseOutcome? License { get; set; }
}
