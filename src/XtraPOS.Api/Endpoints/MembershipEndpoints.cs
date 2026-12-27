using Microsoft.AspNetCore.DataProtection;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using XtraPOS.Api.Customers;
using XtraPOS.Api.Data;
using XtraPOS.Api.Diagnostics;
using XtraPOS.Api.Membership;
using XtraPOS.Api.Security;
using XtraPOS.Api.Setup;

namespace XtraPOS.Api.Endpoints;

public static class MembershipEndpoints
{
    public static void MapMembershipEndpoints(this WebApplication app)
    {
        app.MapGet("/api/membership/config", (MembershipService membership) => Results.Ok(new
        {
            enabled = membership.Options.Enabled,
            googleLoginEnabled = membership.Options.GoogleLoginEnabled && !string.IsNullOrWhiteSpace(membership.Options.GoogleClientId),
            appleLoginEnabled = membership.Options.AppleLoginEnabled && !string.IsNullOrWhiteSpace(membership.Options.AppleClientId),
            requireVerificationForSpecialPrices = membership.Options.RequireVerificationForSpecialPrices,
            pollingIntervalMs = membership.Options.VerificationPollingIntervalMs,
            publicOrigin = XtraPOS.Api.Membership.MembershipLinks.PhoneOrigin(membership.Options.PublicOrigin, null)
        }));

        app.MapGet("/api/membership/auth/google/start", (HttpContext http, MembershipAuthService auth, CancellationToken cancellationToken) => StartAsync(http, auth, "Google", cancellationToken));
        app.MapGet("/api/membership/auth/google/callback", (HttpContext http, MembershipAuthService auth, MembershipService membership, CancellationToken cancellationToken) => CallbackAsync(http, auth, membership, "Google", cancellationToken));
        app.MapGet("/api/membership/auth/apple/start", (HttpContext http, MembershipAuthService auth, CancellationToken cancellationToken) => StartAsync(http, auth, "Apple", cancellationToken));
        app.MapPost("/api/membership/auth/apple/callback", (HttpContext http, MembershipAuthService auth, MembershipService membership, CancellationToken cancellationToken) => CallbackAsync(http, auth, membership, "Apple", cancellationToken));
        app.MapPost("/api/membership/enrollment/link", LinkAsync);
        app.MapPost("/api/membership/enrollment-qr", CreateEnrollmentQrAsync);
        app.MapGet("/api/membership/enrollment-qr/{token}", ReadEnrollmentQrAsync);
        app.MapPost("/api/membership/enrollment/prove", ProveAsync);
        app.MapPost("/api/membership/enrollment/commit", CommitAsync);
        app.MapGet("/api/membership/enrollment/attempt/{attemptId:guid}/taken", AttemptTakenAsync);

        app.MapGet("/api/membership/verify/{token}", (string token, HttpContext http, MembershipService membership, CancellationToken cancellationToken) =>
        {
            var csrf = MembershipTokens.CreateOpaqueToken();
            http.Response.Cookies.Append(MembershipService.CsrfCookie, csrf, new CookieOptions { HttpOnly = false, Secure = http.Request.IsHttps, SameSite = SameSiteMode.Lax, IsEssential = true });
            return membership.PublicStatusAsync(token, cancellationToken);
        });

        app.MapPost("/api/membership/verify/{token}/complete", async (string token, HttpContext http, MembershipService membership, CancellationToken cancellationToken) =>
        {
            var origin = http.Request.Headers.Origin.ToString();
            if (!string.IsNullOrWhiteSpace(origin) && !string.Equals(origin, $"{http.Request.Scheme}://{http.Request.Host}", StringComparison.OrdinalIgnoreCase))
            {
                return Results.Json(new { code = "MEMBERSHIP_CSRF" }, statusCode: StatusCodes.Status400BadRequest);
            }
            var csrf = http.Request.Headers["X-Membership-CSRF"].ToString();
            if (string.IsNullOrWhiteSpace(csrf) || !http.Request.Cookies.TryGetValue(MembershipService.CsrfCookie, out var cookie) || !string.Equals(csrf, cookie, StringComparison.Ordinal))
            {
                return Results.Json(new { code = "MEMBERSHIP_CSRF" }, statusCode: StatusCodes.Status400BadRequest);
            }

            http.Request.Cookies.TryGetValue(MembershipService.SessionCookie, out var session);
            try
            {
                await membership.CompleteAsync(token, session, cancellationToken);
                return Results.Ok(new { status = "Verified" });
            }
            catch (MembershipException exception)
            {
                return Results.Json(new { code = exception.Code, message = Arabic(exception.Code) }, statusCode: StatusCodes.Status409Conflict);
            }
        });

        app.MapGet("/api/membership/counter/{token}", (string token, HttpContext http, MembershipService membership, CancellationToken cancellationToken) =>
        {
            var csrf = MembershipTokens.CreateOpaqueToken();
            http.Response.Cookies.Append(MembershipService.CsrfCookie, csrf, new CookieOptions { HttpOnly = false, Secure = http.Request.IsHttps, SameSite = SameSiteMode.Lax, IsEssential = true });
            return membership.CounterStatusAsync(token, cancellationToken);
        });
        // «لست أنا»: ينسى الموبايل الحساب المحفوظ فيختار الزبون حساباً آخر.
        app.MapPost("/api/membership/forget", (HttpContext http) =>
        {
            http.Response.Cookies.Delete(MembershipRememberCookie.Name, new CookieOptions { Path = "/" });
            return Results.Ok(new { forgotten = true });
        });
        app.MapPost("/api/membership/counter/{token}/complete", (string token, HttpContext http, MembershipService membership, CancellationToken cancellationToken) => CompleteCounterAsync(token, http, membership, cancellationToken));

        app.MapGet("/api/pos/membership-counter", CounterTokenAsync);
        app.MapPost("/api/pos/membership-counter/watch", WatchCounterAsync);
        app.MapGet("/api/pos/membership-counter/result", CounterResultAsync);
        app.MapPost("/api/pos/membership-counter/link", LinkCounterAsync);

        var pos = app.MapGroup("/api/pos/membership-verifications");
        pos.MapPost("", CreateAsync);
        pos.MapGet("/{id:guid}", ReadAsync);
        pos.MapPost("/{id:guid}/cancel", CancelAsync);
        pos.MapPost("/cancel-sale", CancelSaleAsync);

        var staff = app.MapGroup("/api/customers/{id:guid}/membership");
        staff.MapGet("", SummaryAsync);
        staff.MapPost("/revoke-all", RevokeAllAsync);
        staff.MapPost("/unlink", UnlinkAsync);
        staff.MapPost("/accounts/{identityId:guid}/unlink", UnlinkAccountAsync);
        staff.MapGet("/exception", ReadExceptionAsync);
        staff.MapPost("/exception", MarkExceptionAsync);
        staff.MapPost("/exception/approve", ApproveExceptionAsync);
    }

    private static async Task<IResult> StartAsync(HttpContext http, MembershipAuthService auth, string provider, CancellationToken cancellationToken)
    {
        try
        {
            var enrollment = http.Request.Query["enrollment"].ToString();
            var returnPath = SafeMembershipReturn(http.Request.Query["return"].ToString());
            var start = await auth.BeginAsync(provider, RedirectUri(http, provider), cancellationToken, string.IsNullOrWhiteSpace(enrollment) ? null : enrollment, returnPath);
            return Results.Redirect(start.AuthorizeUrl);
        }
        catch (MembershipException exception)
        {
            return Results.Json(new { code = exception.Code, provider }, statusCode: StatusCodes.Status503ServiceUnavailable);
        }
    }

    private static async Task<IResult> CallbackAsync(HttpContext http, MembershipAuthService auth, MembershipService membership, string provider, CancellationToken cancellationToken)
    {
        var form = http.Request.HasFormContentType ? await http.Request.ReadFormAsync(cancellationToken) : null;
        var code = http.Request.Query["code"].ToString();
        var state = http.Request.Query["state"].ToString();
        var idToken = http.Request.Query["id_token"].ToString();
        if (form is not null)
        {
            if (string.IsNullOrWhiteSpace(code)) code = form["code"].ToString();
            if (string.IsNullOrWhiteSpace(state)) state = form["state"].ToString();
            if (string.IsNullOrWhiteSpace(idToken)) idToken = form["id_token"].ToString();
        }
        try
        {
            var result = await auth.FinishAsync(provider, code, idToken, state, RedirectUri(http, provider), cancellationToken);
            var back = ReturnFromState(state);
            if (!string.IsNullOrWhiteSpace(result.SessionSecret))
            {
                http.Response.Cookies.Append(MembershipService.SessionCookie, result.SessionSecret, SessionCookie(http));
                return Results.Redirect(back ?? "/membership/ready");
            }
            if (back is not null && result.Code == "MEMBERSHIP_OWNERSHIP_PROOF_REQUIRED")
            {
                const string counterPrefix = "/membership/counter/";
                if (back.StartsWith(counterPrefix, StringComparison.Ordinal))
                {
                    var counterToken = back[counterPrefix.Length..];
                    if (membership.CounterRelayRecognized(counterToken))
                    {
                        RememberOnPhone(http, membership.CounterRelayIdentity(counterToken));
                        // نجح التحقق: الموبايل يعرض النجاح مباشرة، فلا يتأثر بالتقاط شاشة البيع للنتيجة ومسحها قبل رجوعه.
                        return Results.Redirect(back + "?verified=1");
                    }

                    try
                    {
                        if (Guid.TryParse(result.ReturnPath, out var unlinkedAttempt))
                        {
                            await membership.MarkCounterUnlinkedAsync(counterToken, unlinkedAttempt, cancellationToken);
                        }
                        else
                        {
                            await membership.MarkCounterAsync(counterToken, "Unlinked", null, cancellationToken);
                        }
                    }
                    catch (Exception exception) when (exception is MembershipException or SqlException)
                    {
                    }
                }
                return Results.Redirect(back + "?unlinked=1");
            }
            if (result.Code == "MEMBERSHIP_PROVIDER_CONFLICT")
            {
                return Results.Redirect("/membership/ready?conflict=1");
            }
            if (result.Code == "MEMBERSHIP_OWNERSHIP_PROOF_REQUIRED" && Guid.TryParse(result.ReturnPath, out var attemptId))
            {
                return Results.Redirect($"/membership/ready?pending={attemptId}");
            }
            return Results.Json(new { code = result.Code ?? "MEMBERSHIP_OWNERSHIP_PROOF_REQUIRED" }, statusCode: StatusCodes.Status409Conflict);
        }
        catch (MembershipException exception)
        {
            return Results.Json(new { code = exception.Code }, statusCode: StatusCodes.Status409Conflict);
        }
    }

    private static async Task<IResult> ReadEnrollmentQrAsync(string token, HttpContext http, AuthService auth, MembershipService membership, BranchAgentWorker agent, CancellationToken cancellationToken)
    {
        if (await auth.GetCurrentAsync(http, cancellationToken) is null) return Results.Unauthorized();
        try
        {
            var read = await membership.ReadEnrollmentQrAsync(token, cancellationToken);
            var localHost = http.RequestServices.GetService<XtraPOS.Api.Setup.LocalAppHostState>();
            if (localHost?.BaseUrl is not null && read.Status is "Pending" or "Missing")
            {
                var remote = await agent.ReadEnrollmentAsync(token, cancellationToken);
                if (remote?.AttemptId is not null && !string.IsNullOrWhiteSpace(remote.Subject))
                {
                    await membership.ImportSharedEnrollmentAsync(token, remote, cancellationToken);
                    read = await membership.ReadEnrollmentQrAsync(token, cancellationToken);
                }
            }
            return Results.Ok(new { status = read.Status, provider = read.Provider, display = read.Display, attemptId = read.AttemptId });
        }
        catch (MembershipException exception)
        {
            return Results.Json(new { code = exception.Code, message = Arabic(exception.Code) }, statusCode: StatusCodes.Status503ServiceUnavailable);
        }
    }

    private static async Task<IResult> CreateEnrollmentQrAsync(HttpContext http, AuthService auth, MembershipService membership, BranchAgentWorker agent, EnrollmentQrRequest? request, CancellationToken cancellationToken)
    {
        var current = await auth.GetCurrentAsync(http, cancellationToken);
        if (current is null) return Results.Unauthorized();
        var device = await auth.GetPosDeviceContextAsync(http, cancellationToken);
        var businessId = device?.BusinessId ?? await auth.GetDeviceBusinessIdAsync(http, cancellationToken);
        if (businessId is null || businessId == Guid.Empty)
        {
            DiagnosticLog.Write(http.RequestServices.GetRequiredService<IHostEnvironment>(), "enrollment-qr", "no business id for the signed-in device");
            return Results.Json(new { code = "MEMBERSHIP_SERVER_UNAVAILABLE", message = "تعذر تحديد نشاط هذا الجهاز." }, statusCode: StatusCodes.Status503ServiceUnavailable);
        }
        try
        {
            Guid? enrollmentCustomer = request?.CustomerId is Guid customerId && customerId != Guid.Empty ? customerId : null;
            var localHost = http.RequestServices.GetService<LocalAppHostState>();
            var requestOrigin = $"{http.Request.Scheme}://{http.Request.Host}";
            var origin = localHost?.BaseUrl is not null
                ? MembershipLinks.BranchEnrollmentOrigin(membership.Options.PublicOrigin, localHost.PhoneOrigin)
                : MembershipLinks.EnrollmentOrigin(membership.Options.PublicOrigin, localHost?.BaseUrl, requestOrigin);
            string token;
            DateTime expires;
            if (localHost?.BaseUrl is not null)
            {
                var created = await membership.CreateBranchEnrollmentQrAsync(businessId.Value, current.UserId, enrollmentCustomer, cancellationToken);
                token = created.Token;
                expires = created.ExpiresAtUtc;
                if (MembershipLinks.IsPhoneReachable(origin))
                {
                    // «بطاقة المحفظة»: الموقع العام يرسم بطاقة هذا الزبون باسمه وتصنيفه وتصميم الشركة.
                    var wallet = http.RequestServices.GetRequiredService<MembershipWalletService>();
                    var face = await wallet.CustomerFaceAsync(businessId.Value, enrollmentCustomer, cancellationToken);
                    var published = await agent.PublishEnrollmentAsync(new SharedEnrollmentPublish
                    {
                        EnrollmentId = created.EnrollmentId,
                        BusinessId = businessId.Value,
                        CustomerId = enrollmentCustomer,
                        CashierUserId = current.UserId,
                        Token = token,
                        ExpiresAtUtc = expires,
                        ShopName = face.ShopName,
                        Card = await wallet.DesignForPublishAsync(businessId.Value, cancellationToken),
                        CustomerName = MembershipWalletCard.CleanName(request?.CustomerName) ?? face.Name,
                        CustomerPhone = MembershipWalletCard.CleanPhone(request?.CustomerPhone) ?? face.Phone,
                        Tier = face.Tier ?? MembershipShop.Clean(request?.Tier),
                    }, cancellationToken);
                    if (!published)
                    {
                        DiagnosticLog.Write(http.RequestServices.GetRequiredService<IHostEnvironment>(), "enrollment-qr", "public-publish-failed");
                        return Results.Json(new { message = "تعذر تجهيز رابط العضوية على الخادم العام." }, statusCode: StatusCodes.Status503ServiceUnavailable);
                    }
                }
            }
            else
            {
                var created = await membership.CreateEnrollmentQrAsync(businessId.Value, current.UserId, enrollmentCustomer, cancellationToken);
                token = created.Token;
                expires = created.ExpiresAtUtc;
            }
            DiagnosticLog.Write(http.RequestServices.GetRequiredService<IHostEnvironment>(), "enrollment-qr", "created");
            return Results.Ok(new { token, expiresAtUtc = expires, enrollUrl = origin + "/membership/enroll/" + token });
        }
        catch (MembershipException exception)
        {
            DiagnosticLog.Write(http.RequestServices.GetRequiredService<IHostEnvironment>(), "enrollment-qr", exception.Code);
            return Results.Json(new { code = exception.Code, message = Arabic(exception.Code) }, statusCode: StatusCodes.Status503ServiceUnavailable);
        }
        catch (Exception exception)
        {
            DiagnosticLog.Write(http.RequestServices.GetRequiredService<IHostEnvironment>(), "enrollment-qr", exception.GetType().Name + " " + exception.Message);
            return Results.Json(new { message = "تعذر توليد رمز العضوية. التفاصيل في سجل التشخيص." }, statusCode: StatusCodes.Status500InternalServerError);
        }
    }

    private static async Task<IResult> ProveAsync(MembershipAuthService auth, MembershipProveRequest? request, CancellationToken cancellationToken)
    {
        if (request is null || request.AttemptId == Guid.Empty || request.VerificationId == Guid.Empty) return Results.BadRequest(new { code = "MEMBERSHIP_OWNERSHIP_PROOF_REQUIRED" });
        try
        {
            await auth.ProveOwnershipAsync(request.AttemptId, request.VerificationId, request.Destination, request.Otp, cancellationToken);
            return Results.Ok(new { pending = true, linked = false });
        }
        catch (MembershipException exception)
        {
            return Results.Json(new { code = exception.Code }, statusCode: StatusCodes.Status409Conflict);
        }
        catch (CustomerMasterException)
        {
            return Results.Json(new { code = "MEMBERSHIP_OWNERSHIP_PROOF_REQUIRED" }, statusCode: StatusCodes.Status409Conflict);
        }
    }

    private static async Task<IResult> AttemptTakenAsync(Guid attemptId, Guid? customerId, HttpContext http, AuthService authService, MembershipAuthService auth, CancellationToken cancellationToken)
    {
        var current = await authService.GetCurrentAsync(http, cancellationToken);
        if (current is null) return Results.Unauthorized();
        var taken = await auth.AttemptIdentityTakenAsync(attemptId, customerId, cancellationToken);
        return Results.Ok(new { taken });
    }

    private static async Task<IResult> CommitAsync(HttpContext http, AuthService authService, MembershipAuthService auth, MembershipCommitRequest? request, CancellationToken cancellationToken)
    {
        var current = await authService.GetCurrentAsync(http, cancellationToken);
        if (current is null) return Results.Unauthorized();
        if (request is null || request.AttemptId == Guid.Empty || request.CustomerId == Guid.Empty) return Results.BadRequest(new { code = "MEMBERSHIP_OWNERSHIP_PROOF_REQUIRED" });
        try
        {
            await auth.CommitNewCustomerAsync(request.AttemptId, request.CustomerId, cancellationToken);
            return Results.Ok(new { linked = true });
        }
        catch (MembershipException exception)
        {
            DiagnosticLog.Write(http.RequestServices.GetRequiredService<IHostEnvironment>(), "customer-identity", exception.Code);
            return Results.Json(new { code = exception.Code }, statusCode: StatusCodes.Status409Conflict);
        }
    }

    private static async Task<IResult> LinkAsync(HttpContext http, MembershipAuthService auth, MembershipLinkRequest? request, CancellationToken cancellationToken)
    {
        if (request is null) return Results.BadRequest(new { code = "MEMBERSHIP_OWNERSHIP_PROOF_REQUIRED" });
        try
        {
            var secret = await auth.LinkAsync(request.AttemptId, request.CustomerId, request.VerificationId, request.Otp, cancellationToken);
            http.Response.Cookies.Append(MembershipService.SessionCookie, secret, SessionCookie(http));
            return Results.Ok(new { linked = true });
        }
        catch (MembershipException exception)
        {
            var status = exception.Code == "BLOCKED_EXTERNAL_CONFIG" ? StatusCodes.Status503ServiceUnavailable : StatusCodes.Status409Conflict;
            return Results.Json(new { code = exception.Code }, statusCode: status);
        }
    }

    private static async Task<IResult> ReadExceptionAsync(Guid id, HttpContext http, AuthService auth, SqlConnectionFactory connections, CancellationToken cancellationToken)
    {
        var current = await auth.GetCurrentAsync(http, cancellationToken);
        if (current is null) return Results.Unauthorized();
        await using var connection = new SqlConnection(connections.CreateBranchConnectionString());
        await connection.OpenAsync(cancellationToken);
        await using var command = new SqlCommand("SELECT MembershipExceptionAt, MembershipExceptionApprovedAt FROM dbo.Customers WHERE CustomerID = @id;", connection);
        command.Parameters.AddWithValue("@id", id);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken)) return Results.NotFound();
        var marked = !reader.IsDBNull(0);
        var approved = !reader.IsDBNull(1);
        return Results.Ok(new { pending = marked && !approved });
    }

    private static async Task<IResult> MarkExceptionAsync(Guid id, HttpContext http, AuthService auth, PermissionService permissions, SqlConnectionFactory connections, MembershipService membership, CancellationToken cancellationToken)
    {
        var current = await auth.GetCurrentAsync(http, cancellationToken);
        if (current is null) return Results.Unauthorized();
        var allowed = current.Permissions.Contains(PermissionCodes.SystemAdminister, StringComparer.Ordinal) || await permissions.HasPermissionAsync(current.UserId, PermissionCodes.CustomersManage, cancellationToken);
        if (!allowed) return Results.Forbid();
        await WriteExceptionAsync(connections, membership, id, current.UserId, approve: false, cancellationToken);
        return Results.Ok(new { pending = true });
    }

    private static async Task<IResult> ApproveExceptionAsync(Guid id, HttpContext http, AuthService auth, PermissionService permissions, SqlConnectionFactory connections, MembershipService membership, CancellationToken cancellationToken)
    {
        var current = await auth.GetCurrentAsync(http, cancellationToken);
        if (current is null) return Results.Unauthorized();
        if (!await permissions.HasPermissionAsync(current.UserId, PermissionCodes.SystemAdminister, cancellationToken) && !current.Permissions.Contains(PermissionCodes.SystemAdminister, StringComparer.Ordinal)) return Results.Forbid();
        await WriteExceptionAsync(connections, membership, id, current.UserId, approve: true, cancellationToken);
        return Results.Ok(new { pending = false });
    }

    private static async Task WriteExceptionAsync(SqlConnectionFactory connections, MembershipService membership, Guid customerId, Guid actorId, bool approve, CancellationToken cancellationToken)
    {
        var branchSql = approve
            ? "UPDATE dbo.Customers SET MembershipExceptionApprovedAt = SYSUTCDATETIME(), UpdatedAt = SYSUTCDATETIME() WHERE CustomerID = @id AND MembershipExceptionAt IS NOT NULL;"
            : "UPDATE dbo.Customers SET MembershipExceptionAt = SYSUTCDATETIME(), MembershipExceptionByUserID = @actor, MembershipExceptionApprovedAt = NULL, UpdatedAt = SYSUTCDATETIME() WHERE CustomerID = @id;";
        await using (var connection = new SqlConnection(connections.CreateBranchConnectionString()))
        {
            await connection.OpenAsync(cancellationToken);
            await using var command = new SqlCommand(branchSql, connection);
            command.Parameters.AddWithValue("@id", customerId);
            command.Parameters.AddWithValue("@actor", actorId);
            await command.ExecuteNonQueryAsync(cancellationToken);
        }
        try
        {
            await using var central = await membership.OpenCentralAsync(cancellationToken);
            await using var command = new SqlCommand(branchSql, central);
            command.Parameters.AddWithValue("@id", customerId);
            command.Parameters.AddWithValue("@actor", actorId);
            await command.ExecuteNonQueryAsync(cancellationToken);
        }
        catch (MembershipException)
        {
        }
    }

    private static string? SafeMembershipReturn(string? value)
    {
        if (string.IsNullOrWhiteSpace(value) || value.Contains('?') || value.Contains('#') || value.Contains('\\') || value.Contains("//")) return null;
        var prefix = value.StartsWith("/membership/verify/", StringComparison.Ordinal) ? "/membership/verify/"
            : value.StartsWith("/membership/counter/", StringComparison.Ordinal) ? "/membership/counter/"
            : null;
        if (prefix is null) return null;
        var token = value[prefix.Length..];
        if (token.Length is < 20 or > 128 || token.Any(item => !char.IsLetterOrDigit(item) && item != '-' && item != '_')) return null;
        return value;
    }

    private static string? ReturnFromState(string? state)
    {
        if (string.IsNullOrWhiteSpace(state)) return null;
        var bar = state.IndexOf('|');
        if (bar < 0 || bar == state.Length - 1) return null;
        return SafeMembershipReturn(state[(bar + 1)..]);
    }

    private static string RedirectUri(HttpContext http, string provider)
    {
        var configured = http.RequestServices.GetRequiredService<Microsoft.Extensions.Options.IOptions<MembershipOptions>>().Value.PublicOrigin;
        var origin = string.IsNullOrWhiteSpace(configured) ? $"{http.Request.Scheme}://{http.Request.Host}" : configured.TrimEnd('/');
        var path = provider == "Apple" ? "/api/membership/auth/apple/callback" : "/api/membership/auth/google/callback";
        return origin + path;
    }

    /// <summary>يحفظ حساب الزبون على موبايله ويجدد المدة كاملة مع كل مسح، فيكفي المسح في المرات القادمة.</summary>
    private static void RememberOnPhone(HttpContext http, MembershipRememberedIdentity? identity)
    {
        if (identity is null) return;
        var protection = http.RequestServices.GetRequiredService<IDataProtectionProvider>();
        http.Response.Cookies.Append(MembershipRememberCookie.Name, MembershipRememberCookie.Protect(protection, identity), new CookieOptions
        {
            HttpOnly = true,
            Secure = http.Request.IsHttps,
            SameSite = SameSiteMode.Lax,
            IsEssential = true,
            Path = "/",
            MaxAge = MembershipRememberCookie.Lifetime,
        });
    }

    private static CookieOptions SessionCookie(HttpContext http)
    {
        var end = MembershipCalendar.EndOfTodayUtc();
        var remaining = end - DateTimeOffset.UtcNow;
        if (remaining < TimeSpan.FromMinutes(1)) remaining = TimeSpan.FromMinutes(1);
        return new CookieOptions
        {
            HttpOnly = true,
            Secure = http.Request.IsHttps,
            SameSite = SameSiteMode.Lax,
            IsEssential = true,
            Path = "/",
            Expires = end,
            MaxAge = remaining
        };
    }

    private static IResult ProviderUnavailable(bool enabled, string? clientId, string provider)
    {
        if (enabled && !string.IsNullOrWhiteSpace(clientId))
        {
            return Results.Json(new { code = "BLOCKED_EXTERNAL_CONFIG", provider, message = "Redirect URI and signing keys are not registered." }, statusCode: StatusCodes.Status503ServiceUnavailable);
        }

        return Results.Json(new { code = "BLOCKED_EXTERNAL_CONFIG", provider }, statusCode: StatusCodes.Status503ServiceUnavailable);
    }

    private static async Task<IResult> CreateAsync(HttpContext http, AuthService auth, MembershipService membership, MembershipCreateRequest? request, CancellationToken cancellationToken)
    {
        var device = await auth.GetPosDeviceContextAsync(http, cancellationToken);
        if (device is null || request is null || request.SaleContextId == Guid.Empty)
        {
            DiagnosticLog.Write(http.RequestServices.GetRequiredService<IHostEnvironment>(), "pos-qr", "rejected");
            return Results.Unauthorized();
        }

        try
        {
            var created = await membership.CreateAsync(device.BusinessId, device.BranchId, device.StationId, device.UserId, request.CustomerId ?? Guid.Empty, request.SaleContextId, cancellationToken);
            DiagnosticLog.Write(http.RequestServices.GetRequiredService<IHostEnvironment>(), "pos-qr", "created");
            var phoneUrl = PhonePage(http, membership, "/membership/verify/" + created.Token);
            if (phoneUrl is null)
            {
                return Results.Json(new { message = "رابط العضوية غير معد على الموقع العام." }, statusCode: StatusCodes.Status503ServiceUnavailable);
            }
            return Results.Ok(new { verificationRequestId = created.VerificationRequestId, token = created.Token, expiresAtUtc = created.ExpiresAtUtc, pollingIntervalMs = created.PollingIntervalMs, phoneUrl });
        }
        catch (MembershipException exception)
        {
            DiagnosticLog.Write(http.RequestServices.GetRequiredService<IHostEnvironment>(), "pos-qr", exception.Code);
            return Results.Json(new { code = exception.Code, message = Arabic(exception.Code) }, statusCode: StatusCodes.Status503ServiceUnavailable);
        }
        catch (Exception exception)
        {
            DiagnosticLog.Write(http.RequestServices.GetRequiredService<IHostEnvironment>(), "pos-qr", exception.GetType().Name + " " + exception.Message);
            return Results.Json(new { message = "تعذر إنشاء رمز العضوية. التفاصيل في سجل التشخيص." }, statusCode: StatusCodes.Status500InternalServerError);
        }
    }

    private static async Task<IResult> ReadAsync(Guid id, HttpContext http, AuthService auth, MembershipService membership, CancellationToken cancellationToken)
    {
        var device = await auth.GetPosDeviceContextAsync(http, cancellationToken);
        if (device is null) return Results.Unauthorized();
        var view = await membership.ReadForPosAsync(device.BusinessId, device.BranchId, device.StationId, id, cancellationToken);
        return view is null ? Results.NotFound(new { code = "MEMBERSHIP_REQUEST_NOT_FOUND" }) : Results.Ok(view);
    }

    private static async Task<IResult> CancelAsync(Guid id, HttpContext http, AuthService auth, MembershipService membership, CancellationToken cancellationToken)
    {
        var device = await auth.GetPosDeviceContextAsync(http, cancellationToken);
        if (device is null) return Results.Unauthorized();
        await membership.CancelAsync(device.BusinessId, device.BranchId, device.StationId, id, cancellationToken);
        return Results.Ok(new { status = "Cancelled" });
    }

    private static async Task<IResult> CancelSaleAsync(HttpContext http, AuthService auth, MembershipService membership, MembershipSaleCancelRequest? request, CancellationToken cancellationToken)
    {
        var device = await auth.GetPosDeviceContextAsync(http, cancellationToken);
        if (device is null || request is null || request.SaleContextId == Guid.Empty) return Results.Unauthorized();
        await membership.CancelSaleAsync(device.BusinessId, device.BranchId, device.StationId, request.SaleContextId, cancellationToken);
        return Results.Ok(new { status = "Cancelled" });
    }

    private static async Task<IResult> SummaryAsync(Guid id, HttpContext http, AuthService auth, PermissionService permissions, MembershipService membership, CancellationToken cancellationToken)
    {
        var current = await auth.GetCurrentAsync(http, cancellationToken);
        if (current is null) return Results.Unauthorized();
        if (!current.Permissions.Contains(PermissionCodes.CustomersView, StringComparer.Ordinal)) return Results.Forbid();
        return Results.Ok(await membership.SummaryAsync(id, cancellationToken));
    }

    private static async Task<IResult> RevokeAllAsync(Guid id, HttpContext http, AuthService auth, PermissionService permissions, MembershipService membership, CancellationToken cancellationToken)
    {
        var current = await auth.GetCurrentAsync(http, cancellationToken);
        if (current is null) return Results.Unauthorized();
        if (!await permissions.HasPermissionAsync(current.UserId, PermissionCodes.CustomersManage, cancellationToken)) return Results.Forbid();
        await membership.RevokeAllAsync(id, cancellationToken);
        return Results.Ok(new { revoked = true });
    }

    private static async Task<IResult> UnlinkAsync(Guid id, HttpContext http, AuthService auth, PermissionService permissions, MembershipService membership, CancellationToken cancellationToken)
    {
        var current = await auth.GetCurrentAsync(http, cancellationToken);
        if (current is null) return Results.Unauthorized();
        if (!await permissions.HasPermissionAsync(current.UserId, PermissionCodes.CustomersManage, cancellationToken)) return Results.Forbid();
        try
        {
            await membership.UnlinkAsync(id, cancellationToken);
            return Results.Ok(new { unlinked = true });
        }
        catch (MembershipException exception)
        {
            return Results.Json(new { code = exception.Code, message = Arabic(exception.Code) }, statusCode: StatusCodes.Status503ServiceUnavailable);
        }
    }

    private static async Task<IResult> UnlinkAccountAsync(Guid id, Guid identityId, HttpContext http, AuthService auth, PermissionService permissions, MembershipService membership, CancellationToken cancellationToken)
    {
        var current = await auth.GetCurrentAsync(http, cancellationToken);
        if (current is null) return Results.Unauthorized();
        if (!await permissions.HasPermissionAsync(current.UserId, PermissionCodes.CustomersManage, cancellationToken)) return Results.Forbid();
        try
        {
            return await membership.UnlinkAccountAsync(id, identityId, cancellationToken)
                ? Results.Ok(new { unlinked = true })
                : Results.NotFound(new { message = "الحساب غير مربوط بهذا الزبون." });
        }
        catch (Exception exception) when (exception is MembershipException or SqlException)
        {
            return Results.Json(new { message = "تعذر إلغاء ربط الحساب." }, statusCode: StatusCodes.Status503ServiceUnavailable);
        }
    }

    internal static string? PhonePage(HttpContext http, MembershipService membership, string path)
    {
        var host = http.RequestServices.GetService<LocalAppHostState>();
        var origin = host?.BaseUrl is not null
            ? MembershipLinks.BranchEnrollmentOrigin(membership.Options.PublicOrigin, host.PhoneOrigin)
            : MembershipLinks.EnrollmentOrigin(membership.Options.PublicOrigin, host?.BaseUrl, $"{http.Request.Scheme}://{http.Request.Host}");
        return MembershipLinks.IsPhoneReachable(origin) ? origin + path : null;
    }

    private static string Arabic(string code) => code switch
    {
        "MEMBERSHIP_QR_EXPIRED" => "انتهت صلاحية الرمز. اطلب رمزًا جديدًا من الكاشير.",
        "MEMBERSHIP_WRONG_CUSTOMER" => "هذا الحساب لا يطابق الزبون المحدد.",
        "MEMBERSHIP_SESSION_REQUIRED" => "يلزم تسجيل الدخول إلى العضوية.",
        "MEMBERSHIP_SERVER_UNAVAILABLE" => "التحقق من العضوية غير متاح.",
        _ => "تعذر التحقق من العضوية."
    };

    private static async Task<IResult> CounterTokenAsync(HttpContext http, AuthService auth, MembershipService membership, CancellationToken cancellationToken)
    {
        var device = await auth.GetPosDeviceContextAsync(http, cancellationToken);
        if (device is null) return Results.Unauthorized();
        var counter = await membership.EnsureCounterTokenAsync(device.BusinessId, device.BranchId, device.StationId, cancellationToken);
        string? stamp = null;
        var agent = http.RequestServices.GetService<BranchAgentWorker>();
        if (agent is not null)
        {
            // تصميم «بطاقة المحفظة» يُنشر مع الرمز، فيرسم الموقع العام البطاقة باسم الشركة وألوانها.
            var wallet = http.RequestServices.GetRequiredService<MembershipWalletService>();
            var (card, iconVersion) = await wallet.PublishStateAsync(device.BusinessId, cancellationToken);
            await agent.PublishCounterAsync(
                counter.Token,
                await membership.ReadCounterShopAsync(counter.Token, cancellationToken),
                cancellationToken,
                card ?? new MembershipCardDesign(),
                null,
                device.BusinessId,
                iconVersion ?? "",
                async answer =>
                {
                    stamp = answer.Stamp;
                    // الموقع يسلّم مفتاح توقيع الرموز (يُحفظ هنا للتحقق بلا شبكة)، ويطلب الأيقونة إن تغيّرت.
                    http.RequestServices.GetRequiredService<MembershipCodeSecrets>().Remember(device.BusinessId, answer.CodeSecret);
                    if (answer.NeedIcon && await wallet.ReadIconAsync(device.BusinessId, cancellationToken) is { } icon)
                    {
                        await agent.PublishCardIconAsync(device.BusinessId, icon, cancellationToken);
                    }
                });
        }
        // الموقع لم يرد (إنترنت الفرع متقطع): الختم نفسه يُحسب هنا بمفتاح الشركة المحفوظ على هذا الجهاز،
        // فلا يظهر رمز بلا ختم يرفضه الموقع حين يمسحه الزبون من هاتفه (حالة الفرع الأول 19 ديسمبر 2026).
        var siteStamp = stamp is not null;
        stamp ??= agent is null
            ? null
            : MembershipCounterStamp.Create(http.RequestServices.GetService<MembershipCodeSecrets>()?.Find(device.BusinessId), counter.Token, DateTime.UtcNow);
        var phoneUrl = PhonePage(http, membership, "/membership/counter/" + counter.Token);
        if (phoneUrl is null)
        {
            return Results.Json(new { message = "رابط العضوية غير معد على الموقع العام." }, statusCode: StatusCodes.Status503ServiceUnavailable);
        }
        // stamp: ختم يصدره الموقع ويتجدد كل دقيقة؛ شاشة البيع تعيد طلبه وترسم الرمز به، فلا ينفع رابط محفوظ.
        // online: الموقع ردّ الآن (يلوّن «إدخال OTP»)؛ الختم وحده قد يكون محلياً.
        return Results.Ok(new { token = counter.Token, day = counter.Day.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture), phoneUrl, stamp, online = siteStamp });
    }

    private static async Task<IResult> WatchCounterAsync(HttpContext http, AuthService auth, MembershipService membership, CounterWatchRequest? request, CancellationToken cancellationToken)
    {
        var device = await auth.GetPosDeviceContextAsync(http, cancellationToken);
        if (device is null || request is null || request.SaleContextId == Guid.Empty) return Results.Unauthorized();
        await membership.WatchCounterAsync(device.StationId, request.SaleContextId, request.CustomerId, cancellationToken);
        if (!await PublishSaleCustomerAsync(http, membership, device, request, cancellationToken))
        {
            await PublishLiveCounterAsync(http, membership, device.StationId, cancellationToken);
        }
        return Results.Ok(new { watching = true });
    }

    private static readonly System.Collections.Concurrent.ConcurrentDictionary<Guid, (string Key, long At)> PublishedSaleCustomers = new();

    /// <summary>
    /// «العضوية بالبصمة»: الزبون المُدخل في البيع يُنشر مع رمز النقطة (عند تغيّره، ثم كل دقيقة)، فإذا مسح رمز
    /// شاشة الزبون ظهرت بطاقته باسمه وتصنيفه كما في شاشة البيع. يعيد true إن نُشر الآن.
    /// </summary>
    private static async Task<bool> PublishSaleCustomerAsync(HttpContext http, MembershipService membership, PosDeviceContext device, CounterWatchRequest request, CancellationToken cancellationToken)
    {
        var agent = http.RequestServices.GetService<BranchAgentWorker>();
        if (agent is null) return false;
        // Card=false: شاشة البيع لا تسمح الآن ببطاقة باسم هذا الزبون (له عضوية ولم يضغط البائع «إضافة حساب آخر»).
        var customerId = request.Card != false && request.CustomerId is Guid id && id != Guid.Empty ? id : (Guid?)null;
        var key = customerId is Guid known ? $"{request.SaleContextId:N}{known:N}" : "";
        var now = Environment.TickCount64;
        if (PublishedSaleCustomers.TryGetValue(device.StationId, out var last) && last.Key == key && (key.Length == 0 || now - last.At < 60_000)) return false;
        try
        {
            var token = await membership.ReadCounterTokenAsync(device.StationId, cancellationToken);
            if (string.IsNullOrWhiteSpace(token)) return false;
            var face = customerId is null
                ? default
                : await http.RequestServices.GetRequiredService<MembershipWalletService>().CustomerFaceAsync(device.BusinessId, customerId, cancellationToken);
            var published = await agent.PublishCounterAsync(
                token,
                await membership.ReadCounterShopAsync(token, cancellationToken),
                cancellationToken,
                null,
                new MembershipCounterCustomer(key, face.Name, face.Phone, face.Tier));
            if (published) PublishedSaleCustomers[device.StationId] = (key, now);
            return published;
        }
        catch (Exception exception) when (exception is MembershipException or SqlException)
        {
            return false;
        }
    }

    private static async Task<IResult> CounterResultAsync(HttpContext http, AuthService auth, MembershipService membership, CancellationToken cancellationToken)
    {
        var device = await auth.GetPosDeviceContextAsync(http, cancellationToken);
        if (device is null) return Results.Unauthorized();
        string? token = null;
        SharedCounterView? remote = null;
        try
        {
            token = await membership.ReadCounterTokenAsync(device.StationId, cancellationToken);
            var agent = http.RequestServices.GetService<BranchAgentWorker>();
            if (agent is not null && !string.IsNullOrWhiteSpace(token))
            {
                remote = await agent.ReadCounterAsync(token, cancellationToken);
                if (remote is not null)
                {
                    await membership.ApplyRemoteCounterAsync(token, remote, cancellationToken);
                    // بطاقات ترقية أنشأها أعضاء قدامى على هواتفهم: تُربط بزبائن حساباتهم القديمة.
                    foreach (var upgrade in remote.Upgrades ?? [])
                    {
                        await http.RequestServices.GetRequiredService<MembershipWalletService>().LinkUpgradeAsync(upgrade, cancellationToken);
                    }
                }
            }
        }
        catch (Exception exception) when (exception is MembershipException or SqlException)
        {
        }

        var result = await membership.ConsumeCounterResultAsync(device.StationId, cancellationToken);
        if (result is { Status: "Verified", CustomerId: Guid member } && remote is { Status: "Verified" })
        {
            // عضو قديم تحقق بحسابه: يُنشر اسمه وتصنيفه ليعرض عليه الموقع «فعّل البصمة وثبّت بطاقتك».
            var agent = http.RequestServices.GetService<BranchAgentWorker>();
            var face = agent is null ? null : await http.RequestServices.GetRequiredService<MembershipWalletService>().MemberFaceAsync(device.BusinessId, member, remote.Provider ?? "Google", remote.Subject, cancellationToken);
            if (face is not null) await agent!.PublishMemberAsync(face, cancellationToken);
        }
        if (result.Status != "Waiting" && !string.IsNullOrWhiteSpace(token))
        {
            var agent = http.RequestServices.GetService<BranchAgentWorker>();
            if (agent is not null)
            {
                await agent.ClearCounterAsync(token, cancellationToken);
            }
        }
        return Results.Ok(new { status = result.Status, customerId = result.CustomerId, account = result.Account, provider = result.Provider });
    }

    /// <summary>م3: البائع يضيف زبوناً جديداً للحساب غير المسجّل، أو يربطه بزبون موجود.</summary>
    private static async Task<IResult> LinkCounterAsync(HttpContext http, AuthService auth, PermissionService permissions, MembershipAuthService membershipAuth, CounterLinkRequest? request, CancellationToken cancellationToken)
    {
        var device = await auth.GetPosDeviceContextAsync(http, cancellationToken);
        var current = await auth.GetCurrentAsync(http, cancellationToken);
        if (device is null || current is null) return Results.Unauthorized();
        if (request is null || request.CustomerId == Guid.Empty) return Results.BadRequest(new { message = "اختر الزبون." });
        if (!await permissions.HasPermissionAsync(current.UserId, PermissionCodes.CustomersCreate, cancellationToken)
            && !await permissions.HasPermissionAsync(current.UserId, PermissionCodes.CustomersManage, cancellationToken)
            // قرار المالك 16 ديسمبر 2026: الزبون المُدخل في البيع يمسح رمز الكاونتر بنفسه، فيُربط حسابه به مباشرة
            // لمن يبيع، دون خطوة ربط من البائع (المسح من هاتف الزبون هو إثبات ملكية الحساب).
            && !(request.Routing
                && await permissions.HasPermissionAsync(current.UserId, PermissionCodes.PosSell, cancellationToken)))
        {
            return Results.Json(new { message = "ليست لديك صلاحية ربط حساب بزبون." }, statusCode: StatusCodes.Status403Forbidden);
        }
        try
        {
            var linked = await membershipAuth.LinkCounterIdentityAsync(device.StationId, request.CustomerId, cancellationToken);
            return Results.Ok(new { linked });
        }
        catch (MembershipException exception)
        {
            var message = exception.Code switch
            {
                "MEMBERSHIP_QR_EXPIRED" => "انتهت مهلة الحساب الممسوح. اطلب من الزبون مسح الرمز مرة أخرى.",
                "MEMBERSHIP_PROVIDER_CONFLICT" => "هذا الحساب مربوط بزبون آخر.",
                "MEMBERSHIP_CUSTOMER_INACTIVE" => "الزبون غير نشط.",
                _ => "تعذر ربط الحساب بالزبون.",
            };
            return Results.Json(new { code = exception.Code, message }, statusCode: StatusCodes.Status409Conflict);
        }
    }

    private static async Task PublishLiveCounterAsync(HttpContext http, MembershipService membership, Guid stationId, CancellationToken cancellationToken)
    {
        try
        {
            var agent = http.RequestServices.GetService<BranchAgentWorker>();
            var token = await membership.ReadCounterTokenAsync(stationId, cancellationToken);
            if (agent is not null && !string.IsNullOrWhiteSpace(token))
            {
                await agent.PublishCounterAsync(token, await membership.ReadCounterShopAsync(token, cancellationToken), cancellationToken);
            }
        }
        catch (Exception exception) when (exception is MembershipException or SqlException)
        {
        }
    }

    private static async Task<IResult> CompleteCounterAsync(string token, HttpContext http, MembershipService membership, CancellationToken cancellationToken)
    {
        var origin = http.Request.Headers.Origin.ToString();
        if (!string.IsNullOrWhiteSpace(origin) && !string.Equals(origin, $"{http.Request.Scheme}://{http.Request.Host}", StringComparison.OrdinalIgnoreCase))
        {
            return Results.Json(new { code = "MEMBERSHIP_CSRF" }, statusCode: StatusCodes.Status400BadRequest);
        }
        var csrf = http.Request.Headers["X-Membership-CSRF"].ToString();
        if (string.IsNullOrWhiteSpace(csrf) || !http.Request.Cookies.TryGetValue(MembershipService.CsrfCookie, out var cookie) || !string.Equals(csrf, cookie, StringComparison.Ordinal))
        {
            return Results.Json(new { code = "MEMBERSHIP_CSRF" }, statusCode: StatusCodes.Status400BadRequest);
        }
        http.Request.Cookies.TryGetValue(MembershipService.SessionCookie, out var session);
        http.Request.Cookies.TryGetValue(MembershipRememberCookie.Name, out var rememberedCookie);
        var protection = http.RequestServices.GetRequiredService<IDataProtectionProvider>();
        var remembered = MembershipRememberCookie.Unprotect(protection, rememberedCookie);
        if (remembered is null && !string.IsNullOrWhiteSpace(rememberedCookie)) http.Response.Cookies.Delete(MembershipRememberCookie.Name, new CookieOptions { Path = "/" });
        try
        {
            var status = await membership.CompleteCounterAsync(token, session, remembered, cancellationToken);
            if (remembered is not null && status == "Sent") RememberOnPhone(http, remembered);
            if (!string.IsNullOrWhiteSpace(session))
            {
                http.Response.Cookies.Append(MembershipService.SessionCookie, session, SessionCookie(http));
            }
            return Results.Ok(new { status });
        }
        catch (MembershipException exception)
        {
            return Results.Json(new { code = exception.Code, message = Arabic(exception.Code) }, statusCode: StatusCodes.Status409Conflict);
        }
    }

    private sealed class CounterLinkRequest
    {
        public Guid CustomerId { get; set; }
        public bool Routing { get; set; }
    }

    private sealed class CounterWatchRequest
    {
        public Guid SaleContextId { get; set; }
        public Guid? CustomerId { get; set; }
        public bool? Card { get; set; }
    }

    private sealed class MembershipCreateRequest
    {
        public Guid? CustomerId { get; set; }
        public Guid SaleContextId { get; set; }
    }

    private sealed class MembershipSaleCancelRequest
    {
        public Guid SaleContextId { get; set; }
    }

    private sealed class EnrollmentQrRequest
    {
        public Guid? CustomerId { get; set; }
        // زبون جديد لم يُحفظ بعد: ما كتبه البائع في الشاشة، ليظهر على بطاقة المحفظة.
        public string? CustomerName { get; set; }
        public string? CustomerPhone { get; set; }
        public string? Tier { get; set; }
    }

    private sealed class MembershipProveRequest
    {
        public Guid AttemptId { get; set; }
        public Guid VerificationId { get; set; }
        public string? Destination { get; set; }
        public string? Otp { get; set; }
    }

    private sealed class MembershipCommitRequest
    {
        public Guid AttemptId { get; set; }
        public Guid CustomerId { get; set; }
    }

    private sealed class MembershipLinkRequest
    {
        public Guid AttemptId { get; set; }
        public Guid CustomerId { get; set; }
        public Guid VerificationId { get; set; }
        public string? Otp { get; set; }
    }
}
