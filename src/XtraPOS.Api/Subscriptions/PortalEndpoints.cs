using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Options;
using XtraPOS.Api.Platform;

namespace XtraPOS.Api.Subscriptions;

public sealed record OtpSendBody(string? Purpose, string? Phone, string? Country, string? Channel);
public sealed record OtpVerifyBody(string? Purpose, Guid ChallengeId, string? Code);
public sealed record ProfileBody(string? Email, string? NotifyChannel, string? Language);
public sealed record TokenBody(string? Token);

/// <summary>واجهة العميل ‎/api/account وإشعار الدفع ‎/api/payments/lahza/webhook. الموقع المستضاف فقط.</summary>
public static class PortalEndpoints
{
    private const string OidcCookie = "vp.oidc";
    private const string SessionItem = "vp.session";

    private static string SessionCookie(HttpContext http) => http.Request.IsHttps ? "__Host-vp.session" : "vp.session";
    private static string DeviceCookie(HttpContext http) => http.Request.IsHttps ? "__Host-vp.device" : "vp.device";

    public static void MapPortalEndpoints(this WebApplication app)
    {
        var root = app.MapGroup("/api/account").AddEndpointFilter(GuardAsync);

        root.MapGet("/config", (IOptions<SubscriptionOptions> options, PlatformDatabase platform, PortalOidcService oidc, PortalOtpService otp, IPaymentProvider payments) =>
        {
            var enabled = options.Value.Enabled && platform.IsConfigured;
            return Results.Ok(new
            {
                enabled,
                providers = enabled ? oidc.Providers : [],
                otpChannels = enabled ? otp.Channels : [],
                payments = enabled && payments.IsConfigured,
                emailRequired = payments.EmailRequired,
                supportPhone = options.Value.SupportPhone,
            });
        });

        var open = root.MapGroup("").AddEndpointFilter(OpenPortalAsync);
        open.MapGet("/plans", async (PortalCatalog catalog, PortalOrderService orders, CancellationToken cancellationToken) =>
            Results.Ok((await catalog.PlansAsync(cancellationToken)).Where(orders.CanSell)));

        open.MapPost("/quote", async (OrderInput input, HttpContext http, PortalAccountService accounts, PortalOrderService orders, CancellationToken cancellationToken) =>
        {
            var session = await accounts.FindSessionAsync(http.Request.Cookies[SessionCookie(http)], cancellationToken);
            return Results.Ok(await orders.QuoteAsync(session?.AccountId ?? Guid.Empty, input with { IdempotencyKey = Guid.Empty }, cancellationToken));
        });

        open.MapGet("/offer/{token}", async (string token, SalesService sales, CancellationToken cancellationToken) =>
            Results.Ok(await sales.OpenLinkAsync(token, cancellationToken) ?? throw new PortalException("LINK_INVALID", StatusCodes.Status404NotFound)));

        MapSignIn(open);
        MapAccount(open.MapGroup("").AddEndpointFilter(SignedInAsync));

        // خارج حماية المصدر: يناديه خادم المزود، وحمايته توقيعه.
        app.MapPost("/api/payments/lahza/webhook", async (HttpContext http, IOptions<SubscriptionOptions> options, PlatformDatabase platform, PortalPaymentService payments, CancellationToken cancellationToken) =>
        {
            if (!options.Value.Enabled || !platform.IsConfigured) return Results.NotFound();
            if (http.Request.ContentLength > PortalPaymentService.MaxWebhookBytes) return Results.StatusCode(StatusCodes.Status413PayloadTooLarge);
            using var buffer = new MemoryStream();
            var chunk = new byte[8192];
            int read;
            while ((read = await http.Request.Body.ReadAsync(chunk, cancellationToken)) > 0)
            {
                if (buffer.Length + read > PortalPaymentService.MaxWebhookBytes) return Results.StatusCode(StatusCodes.Status413PayloadTooLarge);
                buffer.Write(chunk, 0, read);
            }

            return await PortalSql.RetryDeadlockAsync(() => payments.ReceiveAsync(buffer.ToArray(), http.Request.Headers["x-lahza-signature"].ToString(), PortalSecurity.Address(http), cancellationToken), cancellationToken) switch
            {
                WebhookResult.Accepted => Results.Ok(),
                WebhookResult.Forged => Results.Unauthorized(),
                _ => Results.BadRequest(),
            };
        });
    }

    private static void MapSignIn(RouteGroupBuilder group)
    {
        group.MapPost("/otp/send", async (OtpSendBody body, HttpContext http, PortalOtpService otp, PortalAccountService accounts, PlatformDatabase platform, CancellationToken cancellationToken) =>
        {
            var purpose = body.Purpose ?? PortalOtpService.Login;
            var origin = Origin(http, create: true);
            try
            {
                if (purpose == PortalOtpService.Login)
                {
                    return Results.Ok(await otp.SendAsync(purpose, body.Phone, body.Country, body.Channel, null, origin, cancellationToken));
                }

                var session = await RequireAsync(http, accounts, cancellationToken);
                if (purpose == PortalOtpService.StepUp)
                {
                    // الرمز إلى رقم الحساب نفسه دائماً، مهما أرسل المتصفح.
                    var own = await accounts.PhoneAsync(session.AccountId, cancellationToken) ?? throw new PortalException("PHONE_INVALID");
                    return Results.Ok(await otp.SendAsync(purpose, own, null, body.Channel, session.AccountId, origin, cancellationToken));
                }

                if (purpose != PortalOtpService.ChangePhone) throw new PortalException("NOT_FOUND");
                Fresh(session);
                return Results.Ok(await otp.SendAsync(purpose, body.Phone, body.Country, body.Channel, session.AccountId, origin, cancellationToken));
            }
            catch (PortalException exception) when (exception.Code == "TOO_MANY")
            {
                await using var connection = await platform.OpenAsync(cancellationToken);
                await VendorService.LogAsync(connection, null, null, "PortalOtpBlocked", purpose, origin.Address, cancellationToken);
                throw;
            }
        });

        group.MapPost("/otp/verify", async (OtpVerifyBody body, HttpContext http, PortalOtpService otp, PortalAccountService accounts, CancellationToken cancellationToken) =>
        {
            var purpose = body.Purpose ?? PortalOtpService.Login;
            var origin = Origin(http, create: false);
            if (purpose == PortalOtpService.Login)
            {
                var phone = await otp.VerifyAsync(purpose, body.ChallengeId, body.Code, null, origin, cancellationToken);
                var accountId = await accounts.SignInAsync("Phone", phone, null, PortalSecurity.Language(http), cancellationToken);
                await OpenSessionAsync(http, accounts, accountId, cancellationToken);
                return Results.Ok(new { signedIn = true });
            }

            var session = await RequireAsync(http, accounts, cancellationToken);
            if (purpose == PortalOtpService.ChangePhone) Fresh(session);
            else if (purpose != PortalOtpService.StepUp) throw new PortalException("NOT_FOUND");
            var verified = await otp.VerifyAsync(purpose, body.ChallengeId, body.Code, session.AccountId, origin, cancellationToken);
            if (purpose == PortalOtpService.StepUp) await accounts.MarkVerifiedAsync(session.TokenHash, cancellationToken);
            else await accounts.ChangePhoneAsync(session, verified, origin.Address, cancellationToken);
            return Results.Ok(new { signedIn = true });
        });

        group.MapPost("/passkeys/login-options", (HttpContext http, PortalAccountService accounts) => Results.Ok(accounts.PasskeyLoginOptions(PortalSecurity.RelyingParty(http))));
        group.MapPost("/passkeys/login", async (PasskeyAnswer body, HttpContext http, PortalAccountService accounts, CancellationToken cancellationToken) =>
        {
            var accountId = await accounts.PasskeyLoginAsync(body, PortalSecurity.RelyingParty(http), PortalSecurity.Origins(http), cancellationToken);
            await OpenSessionAsync(http, accounts, accountId, cancellationToken);
            return Results.Ok(new { signedIn = true });
        });

        group.MapGet("/oauth/{provider}/start", async (string provider, string? purpose, string? next, HttpContext http, PortalOidcService oidc, PortalAccountService accounts, CancellationToken cancellationToken) =>
        {
            try
            {
                var wanted = purpose is "link" or "stepup" ? purpose : "login";
                PortalSession? session = null;
                if (wanted != "login")
                {
                    session = await RequireAsync(http, accounts, cancellationToken);
                    if (wanted == "link") Fresh(session);
                }

                var (url, cookie) = oidc.Start(ProviderName(provider), wanted, session);
                // Apple تعود بـ POST من موقعها، فلا يصل الكوكي إلا بـ SameSite=None. محتواه مشفّر وعمره 10 دقائق.
                http.Response.Cookies.Append(OidcCookie, cookie, new CookieOptions
                {
                    HttpOnly = true, Secure = http.Request.IsHttps, SameSite = http.Request.IsHttps ? SameSiteMode.None : SameSiteMode.Lax,
                    Path = "/api/account/oauth", MaxAge = TimeSpan.FromMinutes(10), IsEssential = true,
                });
                return Results.Redirect(url);
            }
            catch (PortalException exception)
            {
                return Back(exception.Code);
            }
        });
        group.MapGet("/oauth/{provider}/callback", (string provider, string? code, string? state, HttpContext http, PortalOidcService oidc, PortalAccountService accounts, CancellationToken cancellationToken) =>
            OauthCallbackAsync(provider, code, state, http, oidc, accounts, cancellationToken));
        group.MapPost("/oauth/{provider}/callback", async (string provider, HttpContext http, PortalOidcService oidc, PortalAccountService accounts, CancellationToken cancellationToken) =>
        {
            var form = await http.Request.ReadFormAsync(cancellationToken);
            return await OauthCallbackAsync(provider, form["code"], form["state"], http, oidc, accounts, cancellationToken);
        }).DisableAntiforgery();
    }

    private static async Task<IResult> OauthCallbackAsync(string provider, string? code, string? state, HttpContext http, PortalOidcService oidc, PortalAccountService accounts, CancellationToken cancellationToken)
    {
        var cookie = http.Request.Cookies[OidcCookie];
        http.Response.Cookies.Delete(OidcCookie, new CookieOptions { Path = "/api/account/oauth", Secure = http.Request.IsHttps, SameSite = http.Request.IsHttps ? SameSiteMode.None : SameSiteMode.Lax });
        try
        {
            var name = ProviderName(provider);
            var (saved, subject, email) = await oidc.FinishAsync(name, code, state, cookie, cancellationToken);
            if (saved.Purpose == "login")
            {
                var accountId = await accounts.SignInAsync(name, subject, email, "ar", cancellationToken);
                await OpenSessionAsync(http, accounts, accountId, cancellationToken);
                return Back(null);
            }

            // الجلسة التي بدأت العملية، من الكوكي المشفّر: كوكي الجلسة Strict لا يصل في عودة من موقع آخر.
            var owner = saved.AccountId!.Value;
            if (saved.Purpose == "link")
            {
                await accounts.LinkIdentityAsync(owner, name, subject, email, cancellationToken);
            }
            else
            {
                if (!await accounts.OwnsIdentityAsync(owner, name, subject, cancellationToken)) throw new PortalException("IDENTITY_TAKEN");
                await accounts.MarkVerifiedAsync(Convert.FromHexString(saved.SessionHash!), cancellationToken);
            }

            return Back(null);
        }
        catch (PortalException exception)
        {
            return Back(exception.Code);
        }
    }

    private static void MapAccount(RouteGroupBuilder group)
    {
        group.MapGet("/me", async (HttpContext http, PortalAccountService accounts, PortalNotifier notices, CancellationToken cancellationToken) =>
        {
            var session = Session(http);
            return Results.Ok(new
            {
                profile = await accounts.ProfileAsync(session.AccountId, cancellationToken),
                notices = await notices.ListAsync(session.AccountId, cancellationToken),
                fresh = session.IsFresh,
            });
        });
        group.MapPut("/me", async (ProfileBody body, HttpContext http, PortalAccountService accounts, CancellationToken cancellationToken) =>
        {
            await accounts.UpdateAsync(Session(http).AccountId, body.Email, body.NotifyChannel, body.Language, cancellationToken);
            return Results.NoContent();
        });
        group.MapPost("/logout", async (HttpContext http, PortalAccountService accounts, CancellationToken cancellationToken) =>
        {
            await accounts.CloseSessionAsync(Session(http).TokenHash, cancellationToken);
            http.Response.Cookies.Delete(SessionCookie(http), new CookieOptions { Path = "/", Secure = http.Request.IsHttps });
            return Results.NoContent();
        });
        group.MapPost("/logout-others", async (HttpContext http, PortalAccountService accounts, CancellationToken cancellationToken) =>
        {
            await accounts.CloseOtherSessionsAsync(Session(http), cancellationToken);
            return Results.NoContent();
        });

        group.MapPost("/passkeys/options", (HttpContext http, PortalAccountService accounts) =>
            Results.Ok(accounts.PasskeyRegistrationOptions(Fresh(Session(http)), PortalSecurity.RelyingParty(http))));
        group.MapPost("/passkeys", async (PasskeyAnswer body, HttpContext http, PortalAccountService accounts, CancellationToken cancellationToken) =>
        {
            await accounts.RegisterPasskeyAsync(Fresh(Session(http)), body, PortalSecurity.RelyingParty(http), PortalSecurity.Origins(http), cancellationToken);
            return Results.NoContent();
        });
        group.MapDelete("/passkeys", async (HttpContext http, PortalAccountService accounts, CancellationToken cancellationToken) =>
        {
            await accounts.RemovePasskeysAsync(Fresh(Session(http)).AccountId, cancellationToken);
            return Results.NoContent();
        });

        group.MapGet("/subscriptions", async (HttpContext http, PortalLicenseService licenses, CancellationToken cancellationToken) =>
            Results.Ok(await licenses.ListAsync(Session(http).AccountId, cancellationToken)));
        group.MapPost("/subscriptions/{id:guid}/code", async (Guid id, HttpContext http, PortalLicenseService licenses, CancellationToken cancellationToken) =>
            Results.Ok(await licenses.ActivationCodeAsync(Session(http).AccountId, id, cancellationToken)));
        group.MapGet("/subscriptions/{id:guid}/devices", async (Guid id, HttpContext http, PortalLicenseService licenses, VendorService vendors, CancellationToken cancellationToken) =>
        {
            var licenseId = await licenses.OwnedLicenseAsync(Session(http).AccountId, id, cancellationToken);
            if (http.RequestServices.GetService<CompanyCentralResolver>() is { } centrals && await vendors.CompanyIdAsync(licenseId, cancellationToken) is Guid companyId)
            {
                await centrals.SyncSlotsAsync(companyId, cancellationToken);
            }

            return Results.Ok((await vendors.DevicesAsync(licenseId, cancellationToken))
                .Where(device => device.SlotState != LicenseSlots.Removed)
                .Select(device => new { device.DeviceId, device.Name, device.Kind, device.BranchName, active = device.IsActive && device.SlotState != LicenseSlots.Stopped, canResume = !device.IsActive, device.LastSeenAt }));
        });
        group.MapPost("/subscriptions/{id:guid}/devices/{deviceId:guid}/{action:regex(^(stop|resume)$)}", async (Guid id, Guid deviceId, string action, HttpContext http, PortalLicenseService licenses, CancellationToken cancellationToken) =>
        {
            await licenses.SetDeviceActiveAsync(Session(http).AccountId, id, deviceId, action == "resume", PortalSecurity.Address(http), cancellationToken);
            return Results.NoContent();
        });
        group.MapPost("/subscriptions/{id:guid}/transfer", async (Guid id, HttpContext http, PortalLicenseService licenses, IOptions<SubscriptionOptions> options, CancellationToken cancellationToken) =>
        {
            var session = Fresh(Session(http));
            var licenseId = await licenses.OwnedLicenseAsync(session.AccountId, id, cancellationToken);
            var (token, expiresAt) = await licenses.IssueClaimAsync(licenseId, "customer:" + session.AccountId, session.AccountId, cancellationToken);
            return Results.Ok(new { url = ClaimUrl(options.Value, token), expiresAt });
        });
        group.MapPost("/claim", async (TokenBody body, HttpContext http, PortalLicenseService licenses, CancellationToken cancellationToken) =>
            Results.Ok(new { companyName = await licenses.ClaimAsync(Session(http).AccountId, body.Token, PortalSecurity.Address(http), cancellationToken) }));

        group.MapPost("/orders", async (OrderInput input, HttpContext http, PortalOrderService orders, CancellationToken cancellationToken) =>
            Results.Ok(await orders.CreateAsync(Session(http).AccountId, input, cancellationToken)));
        group.MapGet("/orders", async (HttpContext http, PortalOrderService orders, CancellationToken cancellationToken) =>
            Results.Ok(await orders.ListAsync(Session(http).AccountId, null, cancellationToken)));
        group.MapGet("/orders/{id:guid}", async (Guid id, HttpContext http, PortalOrderService orders, PortalPaymentService payments, CancellationToken cancellationToken) =>
        {
            // عودة العميل من صفحة الدفع: نسأل المزود الآن بدل انتظار الإشعار. العنوان نفسه لا يعني شيئاً.
            var accountId = Session(http).AccountId;
            if (await orders.OpenReferenceAsync(accountId, id, cancellationToken) is string reference)
            {
                try
                {
                    await payments.ProcessAsync(reference, cancellationToken);
                }
                catch (PaymentProviderException)
                {
                    // المزود لا يجيب الآن: تبقى الحالة «قيد التحقق» ويعاد السؤال في الخلفية.
                }
            }

            return Results.Ok((await orders.ListAsync(accountId, id, cancellationToken)).FirstOrDefault() ?? throw new PortalException("NOT_FOUND", StatusCodes.Status404NotFound));
        });
        group.MapPost("/orders/{id:guid}/pay", async (Guid id, HttpContext http, PortalOrderService orders, CancellationToken cancellationToken) =>
            Results.Ok(await orders.PayAsync(Session(http).AccountId, id, cancellationToken)));
    }

    public static string ClaimUrl(SubscriptionOptions options, string token) => $"{options.PublicOrigin.TrimEnd('/')}/account#claim={token}";

    // ---------------------------------------------------------------- المرشحات

    private static async ValueTask<object?> GuardAsync(EndpointFilterInvocationContext context, EndpointFilterDelegate next)
    {
        var http = context.HttpContext;
        var language = PortalSecurity.Language(http);
        http.Response.Headers.CacheControl = "no-store";
        try
        {
            if (!PortalSecurity.Allow(http)) throw new PortalException("TOO_MANY", StatusCodes.Status429TooManyRequests);
            // عودة Apple وحدها طلب POST من موقع آخر؛ تحميها state المشفّرة في الكوكي.
            var oauthReturn = http.Request.Path.Value?.EndsWith("/oauth/apple/callback", StringComparison.OrdinalIgnoreCase) == true;
            if (!oauthReturn && !PortalSecurity.IsSameOrigin(http.Request)) throw new PortalException("BAD_ORIGIN", StatusCodes.Status403Forbidden);
            return IsRepeatable(http.Request)
                ? await PortalSql.RetryDeadlockAsync(() => next(context).AsTask(), http.RequestAborted)
                : await next(context);
        }
        catch (PortalException exception)
        {
            return PortalSecurity.Problem(exception, language);
        }
        catch (PlatformException exception)
        {
            return PortalSecurity.Problem(new PortalException("SERVER", exception.Status), language);
        }
        catch (Exception exception) when (exception is SqlException or PaymentProviderException)
        {
            http.RequestServices.GetRequiredService<ILoggerFactory>().CreateLogger("Portal").LogError(exception, "Portal request {Path} failed.", http.Request.Path);
            return PortalSecurity.Problem(new PortalException("SERVER", StatusCodes.Status503ServiceUnavailable), language);
        }
    }

    /// <summary>القراءة، وإنشاء الطلب والدفع: الأخيران يحميهما مفتاح منع التكرار وقفل الطلب.</summary>
    private static bool IsRepeatable(HttpRequest request) =>
        HttpMethods.IsGet(request.Method)
        || request.Path.Value is { } path && path.StartsWith("/api/account/orders", StringComparison.OrdinalIgnoreCase);

    private static async ValueTask<object?> OpenPortalAsync(EndpointFilterInvocationContext context, EndpointFilterDelegate next)
    {
        var services = context.HttpContext.RequestServices;
        if (!services.GetRequiredService<IOptions<SubscriptionOptions>>().Value.Enabled || !services.GetRequiredService<PlatformDatabase>().IsConfigured)
        {
            throw new PortalException("PORTAL_CLOSED", StatusCodes.Status503ServiceUnavailable);
        }

        return await next(context);
    }

    private static async ValueTask<object?> SignedInAsync(EndpointFilterInvocationContext context, EndpointFilterDelegate next)
    {
        var http = context.HttpContext;
        http.Items[SessionItem] = await RequireAsync(http, http.RequestServices.GetRequiredService<PortalAccountService>(), http.RequestAborted);
        return await next(context);
    }

    // ---------------------------------------------------------------- الجلسة

    private static PortalSession Session(HttpContext http) => (PortalSession)http.Items[SessionItem]!;

    private static PortalSession Fresh(PortalSession session) =>
        session.IsFresh ? session : throw new PortalException("VERIFY_AGAIN", StatusCodes.Status403Forbidden);

    private static async Task<PortalSession> RequireAsync(HttpContext http, PortalAccountService accounts, CancellationToken cancellationToken) =>
        await accounts.FindSessionAsync(http.Request.Cookies[SessionCookie(http)], cancellationToken) ?? throw new PortalException("SIGN_IN", StatusCodes.Status401Unauthorized);

    private static async Task OpenSessionAsync(HttpContext http, PortalAccountService accounts, Guid accountId, CancellationToken cancellationToken)
    {
        if (http.Request.Cookies[SessionCookie(http)] is { Length: > 0 and <= 100 } old) await accounts.CloseSessionAsync(PortalTokens.Hash(old), cancellationToken);
        var token = await accounts.OpenSessionAsync(accountId, PortalSecurity.Address(http), http.Request.Headers.UserAgent, cancellationToken);
        http.Response.Cookies.Append(SessionCookie(http), token, new CookieOptions
        {
            HttpOnly = true, Secure = http.Request.IsHttps, SameSite = SameSiteMode.Strict, Path = "/", MaxAge = TimeSpan.FromDays(PortalAccountService.SessionDays), IsEssential = true,
        });
    }

    private static OtpOrigin Origin(HttpContext http, bool create)
    {
        var name = DeviceCookie(http);
        var device = http.Request.Cookies[name];
        if (device is not { Length: > 20 and <= 64 })
        {
            if (!create) throw new PortalException("CODE_EXPIRED");
            device = PortalTokens.New();
            http.Response.Cookies.Append(name, device, new CookieOptions { HttpOnly = true, Secure = http.Request.IsHttps, SameSite = SameSiteMode.Strict, Path = "/", MaxAge = TimeSpan.FromDays(365), IsEssential = true });
        }

        return new OtpOrigin(PortalSecurity.Address(http), device);
    }

    private static string ProviderName(string provider) => provider.ToLowerInvariant() switch
    {
        "google" => "Google",
        "apple" => "Apple",
        _ => throw new PortalException("PROVIDER_OFF", StatusCodes.Status404NotFound),
    };

    private static IResult Back(string? error) => Results.Redirect(error is null ? "/account" : "/account?error=" + error);
}
