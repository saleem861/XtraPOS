using Microsoft.Extensions.Hosting;
using XtraPOS.Api.Credit;
using XtraPOS.Api.Diagnostics;
using XtraPOS.Api.Customers;
using XtraPOS.Api.Security;

namespace XtraPOS.Api.Endpoints;

public static class CustomerEndpoints
{
    public static void MapCustomerEndpoints(this WebApplication app)
    {
        var group = app.MapGroup("/api/customers");
        group.MapGet("/classifications", ClassificationsAsync);
        group.MapGet("/price-types", PriceTypesAsync);
        group.MapGet("/calling-codes", CallingCodesAsync);
        group.MapGet("", ListAsync);
        group.MapGet("/offline-snapshot", OfflineSnapshotAsync);
        group.MapGet("/{id:guid}", GetAsync);
        group.MapPost("", CreateAsync);
        group.MapPut("/{id:guid}", UpdateAsync);
        group.MapDelete("/{id:guid}", DeleteAsync);
        group.MapPost("/{id:guid}/activation", ActivationAsync);
        group.MapPost("/phone-verification/send", SendRegistrationAsync);
        group.MapPost("/phone-verification/verify", VerifyRegistrationAsync);
        group.MapGet("/whatsapp-verification", WhatsAppAvailableAsync);
        group.MapPost("/whatsapp-verification", StartWhatsAppAsync);
        group.MapGet("/whatsapp-verification/{id:guid}", ReadWhatsAppAsync);
        group.MapGet("/{id:guid}/whatsapp-numbers", WhatsAppNumbersAsync);
        group.MapPost("/{id:guid}/whatsapp-numbers", AddWhatsAppNumberAsync);
        group.MapDelete("/{id:guid}/whatsapp-numbers/{numberId:long}", RemoveWhatsAppNumberAsync);
        group.MapGet("/whatsapp-inbox", WhatsAppInboxAsync);
        group.MapPost("/whatsapp-inbox/read", WhatsAppInboxReadAsync);
        group.MapPost("/whatsapp-inbox/reply", WhatsAppInboxReplyAsync);
        app.MapPost("/api/pos/whatsapp-entry", StartWhatsAppEntryAsync);
        app.MapGet("/api/pos/whatsapp-entry/{id:guid}", ReadWhatsAppEntryAsync);
        app.MapPost("/api/pos/whatsapp-entry/{id:guid}/link", LinkWhatsAppEntryAsync);
        app.MapPost("/api/pos/whatsapp-entry/otp", EnterWhatsAppOtpAsync);
        group.MapPost("/{id:guid}/phone-verification/send", SendVerificationAsync);
        group.MapPost("/{id:guid}/phone-verification/verify", VerifyPhoneAsync);
        group.MapGet("/{id:guid}/special-prices", ListSpecialPricesAsync);
        group.MapPost("/{id:guid}/special-prices", SaveSpecialPriceAsync);
        group.MapPut("/{id:guid}/special-prices/{priceId:guid}", UpdateSpecialPriceAsync);
        group.MapGet("/{id:guid}/credit-policy", ReadCreditPolicyAsync);
        group.MapPut("/{id:guid}/credit-policy", SaveCreditPolicyAsync);
    }

    private static async Task<IResult> ClassificationsAsync(
        HttpContext http,
        AuthService auth,
        PermissionService permissions,
        CustomerMasterService customers,
        CancellationToken cancellationToken)
    {
        var caller = await RequireAnyAsync(http, auth, permissions, [PermissionCodes.CustomersView, PermissionCodes.CustomersCreate, PermissionCodes.CustomersManage], cancellationToken);
        if (caller.Result is not null)
        {
            return caller.Result;
        }

        return Results.Ok(await customers.ListClassificationsAsync(await auth.GetDeviceBusinessIdAsync(http, cancellationToken), cancellationToken));
    }

    private static async Task<IResult> PriceTypesAsync(
        HttpContext http,
        AuthService auth,
        PermissionService permissions,
        CustomerMasterService customers,
        CancellationToken cancellationToken)
    {
        var caller = await RequireAnyAsync(http, auth, permissions, [PermissionCodes.CustomersView, PermissionCodes.CustomersCreate, PermissionCodes.CustomersManage], cancellationToken);
        if (caller.Result is not null)
        {
            return caller.Result;
        }

        return Results.Ok(await customers.ListPriceTypesAsync(cancellationToken));
    }

    private static async Task<IResult> CallingCodesAsync(
        HttpContext http,
        AuthService auth,
        PermissionService permissions,
        CancellationToken cancellationToken)
    {
        var caller = await RequireAsync(http, auth, permissions, PermissionCodes.CustomersView, cancellationToken);
        if (caller.Result is not null)
        {
            return caller.Result;
        }

        return Results.Ok(CallingCodes.Distinct());
    }

    private static async Task<IResult> ListAsync(
        HttpContext http,
        AuthService auth,
        PermissionService permissions,
        CustomerMasterService customers,
        string? search,
        string? active,
        Guid? classificationId,
        Guid? priceTypeId,
        int? page,
        int? pageSize,
        CancellationToken cancellationToken)
    {
        var caller = await RequireAsync(http, auth, permissions, PermissionCodes.CustomersView, cancellationToken);
        if (caller.Result is not null)
        {
            return caller.Result;
        }

        if (active is not (null or "" or "active" or "inactive"))
        {
            return Results.BadRequest(new { message = "تصفية الحالة غير صالحة." });
        }

        bool? isActive = active switch
        {
            "active" => true,
            "inactive" => false,
            _ => null,
        };
        try
        {
            return Results.Ok(await customers.ListAsync(
                new CustomerListFilter(search, isActive, classificationId, priceTypeId, page ?? 1, pageSize ?? 50),
                cancellationToken));
        }
        catch (CustomerMasterException exception)
        {
            return Fail(exception);
        }
    }

    private static async Task<IResult> GetAsync(
        HttpContext http,
        AuthService auth,
        PermissionService permissions,
        CustomerMasterService customers,
        Guid id,
        CancellationToken cancellationToken)
    {
        var caller = await RequireAsync(http, auth, permissions, PermissionCodes.CustomersView, cancellationToken);
        if (caller.Result is not null)
        {
            return caller.Result;
        }

        var customer = await customers.GetAsync(id, cancellationToken);
        return customer is null
            ? Results.NotFound(new { message = "الزبون غير موجود." })
            : Results.Ok(customer);
    }

    /// <summary>نسخة الزبائن للحاسوب التابع دون اتصال: صفحات حتى 1000 زبون، لمن يبيع أو يرى الزبائن.</summary>
    private static async Task<IResult> OfflineSnapshotAsync(
        HttpContext http,
        AuthService auth,
        PermissionService permissions,
        CustomerMasterService customers,
        XtraPOS.Api.Membership.MembershipRoutingService routing,
        Guid? after,
        int? take,
        CancellationToken cancellationToken)
    {
        var caller = await RequireAnyAsync(http, auth, permissions, [PermissionCodes.PosSell, PermissionCodes.CustomersView, PermissionCodes.CustomersManage], cancellationToken);
        if (caller.Result is not null)
        {
            return caller.Result;
        }

        try
        {
            var page = await customers.OfflineSnapshotPageAsync(after, take ?? OfflineCustomerPage.MaxTake, cancellationToken);
            return Results.Ok(page with { MayRequireVerification = await routing.MayRequireVerificationAsync(page.BusinessId, cancellationToken) });
        }
        catch (CustomerMasterException exception)
        {
            return Fail(exception);
        }
    }

    private static async Task<IResult> CreateAsync(
        HttpContext http,
        AuthService auth,
        PermissionService permissions,
        CustomerMasterService customers,
        CustomerWriteRequest? request,
        CancellationToken cancellationToken)
    {
        var caller = await RequireAnyAsync(http, auth, permissions, [PermissionCodes.CustomersCreate, PermissionCodes.CustomersManage], cancellationToken);
        if (caller.Result is not null)
        {
            return caller.Result;
        }

        if (request is not null && request.WithoutElectronicId)
        {
            // الاستثناء لمن يدير الزبائن فقط، كما في /membership/exception.
            request.WithoutElectronicId = await permissions.HasPermissionAsync(caller.UserId, PermissionCodes.CustomersManage, cancellationToken)
                || await permissions.HasPermissionAsync(caller.UserId, PermissionCodes.SystemAdminister, cancellationToken);
        }

        try
        {
            return Results.Ok(await customers.CreateAsync(caller.UserId, request, cancellationToken));
        }
        catch (CustomerMasterException exception)
        {
            DiagnosticLog.Write(http.RequestServices.GetRequiredService<IHostEnvironment>(), "customer-save", exception.Message);
            return Fail(exception);
        }
    }

    private static async Task<IResult> UpdateAsync(
        HttpContext http,
        AuthService auth,
        PermissionService permissions,
        CustomerMasterService customers,
        Guid id,
        CustomerWriteRequest? request,
        CancellationToken cancellationToken)
    {
        var caller = await RequireAsync(http, auth, permissions, PermissionCodes.CustomersManage, cancellationToken);
        if (caller.Result is not null)
        {
            return caller.Result;
        }

        try
        {
            return Results.Ok(await customers.UpdateAsync(caller.UserId, id, request, cancellationToken));
        }
        catch (CustomerMasterException exception)
        {
            return Fail(exception);
        }
    }

    private static async Task<IResult> DeleteAsync(
        HttpContext http,
        AuthService auth,
        PermissionService permissions,
        CustomerMasterService customers,
        Guid id,
        CancellationToken cancellationToken)
    {
        var caller = await RequireAsync(http, auth, permissions, PermissionCodes.CustomersManage, cancellationToken);
        if (caller.Result is not null)
        {
            return caller.Result;
        }

        try
        {
            await customers.DeleteAsync(id, cancellationToken);
            return Results.Ok(new { status = "Deleted" });
        }
        catch (CustomerMasterException exception)
        {
            return Fail(exception);
        }
    }

    private static async Task<IResult> ActivationAsync(
        HttpContext http,
        AuthService auth,
        PermissionService permissions,
        CustomerMasterService customers,
        Guid id,
        ActivationBody? request,
        CancellationToken cancellationToken)
    {
        var caller = await RequireAsync(http, auth, permissions, PermissionCodes.CustomersManage, cancellationToken);
        if (caller.Result is not null)
        {
            return caller.Result;
        }

        if (request is null)
        {
            return Results.BadRequest(new { message = "بيانات التفعيل غير صالحة." });
        }

        try
        {
            return Results.Ok(await customers.SetActiveAsync(caller.UserId, id, request.IsActive, request.RowVersion, cancellationToken));
        }
        catch (CustomerMasterException exception)
        {
            return Fail(exception);
        }
    }

    private static async Task<IResult> SendRegistrationAsync(
        HttpContext http,
        AuthService auth,
        PermissionService permissions,
        PhoneVerificationService verification,
        RegistrationSendBody? request,
        CancellationToken cancellationToken)
    {
        var caller = await RequireAnyAsync(http, auth, permissions, [PermissionCodes.CustomersCreate, PermissionCodes.CustomersManage], cancellationToken);
        if (caller.Result is not null)
        {
            return caller.Result;
        }

        try
        {
            return Results.Ok(await verification.SendRegistrationAsync(request?.CustomerNumber, request?.DestinationE164, cancellationToken));
        }
        catch (CustomerMasterException exception)
        {
            return Fail(exception);
        }
    }

    private static async Task<IResult> VerifyRegistrationAsync(
        HttpContext http,
        AuthService auth,
        PermissionService permissions,
        PhoneVerificationService verification,
        RegistrationVerifyBody? request,
        CancellationToken cancellationToken)
    {
        var caller = await RequireAnyAsync(http, auth, permissions, [PermissionCodes.CustomersCreate, PermissionCodes.CustomersManage], cancellationToken);
        if (caller.Result is not null)
        {
            return caller.Result;
        }

        if (request?.VerificationId is not Guid verificationId)
        {
            return Results.BadRequest(new { message = "طلب التحقق غير موجود." });
        }

        try
        {
            await verification.VerifyRegistrationAsync(verificationId, request.DestinationE164, request.Otp, cancellationToken);
            return Results.Ok(new { status = "Verified", verificationId });
        }
        catch (CustomerMasterException exception)
        {
            return Fail(exception);
        }
    }

    private static async Task<IResult> WhatsAppAvailableAsync(HttpContext http, AuthService auth, PermissionService permissions, WhatsAppCustomerVerification verification, CancellationToken cancellationToken)
    {
        var caller = await RequireAnyAsync(http, auth, permissions, [PermissionCodes.CustomersCreate, PermissionCodes.CustomersManage], cancellationToken);
        return caller.Result ?? Results.Ok(new { available = await verification.AvailableAsync(cancellationToken) });
    }

    // رسائل واتساب الواردة لرقم VellPOS: للمدير (إدارة الزبائن أو إدارة النظام).
    /// <summary>رقم VellPOS واحد لكل الشركات وصندوقه لمالكه: مدير شركة سحابية لا يقرأ رسائل غيره.</summary>
    private static bool CloudFollower => XtraPOS.Api.Data.CentralDatabase.IsCustomerName(XtraPOS.Api.CentralHost.CentralFollowerRoute.Current?.DatabaseName);

    private static IResult CloudInboxHidden() =>
        Results.Json(new { message = "رسائل واتساب غير متاحة في هذا الاشتراك." }, statusCode: StatusCodes.Status403Forbidden);

    private static async Task<IResult> WhatsAppInboxAsync(HttpContext http, AuthService auth, PermissionService permissions, XtraPOS.Api.Setup.BranchAgentWorker agent, CancellationToken cancellationToken)
    {
        var caller = await RequireAnyAsync(http, auth, permissions, [PermissionCodes.CustomersManage, PermissionCodes.SystemAdminister], cancellationToken);
        if (caller.Result is not null) return caller.Result;
        if (CloudFollower) return CloudInboxHidden();
        return await agent.WhatsAppInboxAsync(200, cancellationToken) is { } page
            ? Results.Ok(page)
            : Results.Json(new { message = "تعذر قراءة رسائل واتساب. تأكد من الإنترنت وحاول مرة أخرى." }, statusCode: StatusCodes.Status503ServiceUnavailable);
    }

    private static async Task<IResult> WhatsAppInboxReadAsync(XtraPOS.Api.Platform.WhatsAppInboxReadRequest request, HttpContext http, AuthService auth, PermissionService permissions, XtraPOS.Api.Setup.BranchAgentWorker agent, CancellationToken cancellationToken)
    {
        var caller = await RequireAnyAsync(http, auth, permissions, [PermissionCodes.CustomersManage, PermissionCodes.SystemAdminister], cancellationToken);
        if (caller.Result is not null) return caller.Result;
        if (CloudFollower) return CloudInboxHidden();
        if (request.UpTo is not > 0) return Results.BadRequest();
        return await agent.MarkWhatsAppInboxReadAsync(request.UpTo.Value, cancellationToken) ? Results.NoContent() : Results.StatusCode(StatusCodes.Status503ServiceUnavailable);
    }

    /// <summary>رد المدير على رسالة واتساب: يرسله الموقع العام إلى الزبون ويحفظه في الصندوق باسم من أرسله.</summary>
    private static async Task<IResult> WhatsAppInboxReplyAsync(XtraPOS.Api.Platform.WhatsAppInboxReplyRequest request, HttpContext http, AuthService auth, PermissionService permissions, XtraPOS.Api.Setup.BranchAgentWorker agent, CancellationToken cancellationToken)
    {
        var caller = await RequireAnyAsync(http, auth, permissions, [PermissionCodes.CustomersManage, PermissionCodes.SystemAdminister], cancellationToken);
        if (caller.Result is not null) return caller.Result;
        if (CloudFollower) return CloudInboxHidden();
        var text = (request.Text ?? "").Trim();
        if (request.InboxId is not > 0 || text.Length == 0) return Results.BadRequest(new { message = "اكتب نص الرد أولاً." });
        var sender = await auth.GetCurrentAsync(http, cancellationToken);
        var result = await agent.ReplyWhatsAppInboxAsync(request.InboxId.Value, text, sender?.DisplayName, cancellationToken);
        if (result is null) return Results.Json(new { message = "تعذر إرسال الرد. تأكد من الإنترنت وحاول مرة أخرى." }, statusCode: StatusCodes.Status503ServiceUnavailable);
        return result.Sent ? Results.Ok(result) : Results.Json(new { code = result.Code, message = result.Message ?? "تعذر إرسال الرد." }, statusCode: StatusCodes.Status409Conflict);
    }

    private static async Task<IResult> StartWhatsAppAsync(HttpContext http, AuthService auth, PermissionService permissions, WhatsAppCustomerVerification verification, CancellationToken cancellationToken)
    {
        var caller = await RequireAnyAsync(http, auth, permissions, [PermissionCodes.CustomersCreate, PermissionCodes.CustomersManage], cancellationToken);
        if (caller.Result is not null) return caller.Result;
        try
        {
            return Results.Ok(await verification.StartAsync(cancellationToken));
        }
        catch (CustomerMasterException exception)
        {
            return Fail(exception);
        }
    }

    private static async Task<IResult> ReadWhatsAppAsync(HttpContext http, AuthService auth, PermissionService permissions, WhatsAppCustomerVerification verification, Guid id, int? wait, CancellationToken cancellationToken)
    {
        var caller = await RequireAnyAsync(http, auth, permissions, [PermissionCodes.CustomersCreate, PermissionCodes.CustomersManage], cancellationToken);
        if (caller.Result is not null) return caller.Result;
        try
        {
            return Results.Ok(await verification.ReadAsync(id, cancellationToken, waitSeconds: WhatsAppWait(wait)));
        }
        catch (CustomerMasterException exception)
        {
            return Fail(exception);
        }
    }

    private static readonly string[] WhatsAppEntryPermissions = [PermissionCodes.PosSell, PermissionCodes.CustomersCreate, PermissionCodes.CustomersManage];

    /// <summary>شاشة البيع (قرار المالك 25 ديسمبر 2026): رمز واتساب يظهر للزبون بدل رمز البطاقة.</summary>
    private static async Task<IResult> StartWhatsAppEntryAsync(HttpContext http, AuthService auth, PermissionService permissions, WhatsAppCustomerVerification verification, CancellationToken cancellationToken)
    {
        var caller = await RequireAnyAsync(http, auth, permissions, WhatsAppEntryPermissions, cancellationToken);
        if (caller.Result is not null) return caller.Result;
        try
        {
            return Results.Ok(await verification.StartAsync(cancellationToken));
        }
        catch (CustomerMasterException exception)
        {
            return Fail(exception);
        }
    }

    /// <summary>
    /// Customer: الرقم لزبون مسجل فيدخل البيع. Unknown: غير مسجل، ومعه الرقم وطلب تحقق محفوظ للربط أو التسجيل.
    /// غير ذلك كحالات التحقق (Pending، Offline، Expired، NoNumber).
    /// </summary>
    private static async Task<IResult> ReadWhatsAppEntryAsync(HttpContext http, AuthService auth, PermissionService permissions, WhatsAppCustomerVerification verification, CustomerMasterService customers, Guid id, int? wait, CancellationToken cancellationToken)
    {
        var caller = await RequireAnyAsync(http, auth, permissions, WhatsAppEntryPermissions, cancellationToken);
        if (caller.Result is not null) return caller.Result;
        try
        {
            var state = await verification.ReadAsync(id, cancellationToken, save: false, waitSeconds: WhatsAppWait(wait));
            if (state.Status != "Verified" || state.PhoneE164 is not string phone) return Results.Ok(new { status = state.Status });
            if (await customers.FindByWhatsAppAsync(phone, cancellationToken) is Guid customerId)
            {
                // زبون مسجل عُرف بهاتفه أو رقمه: رسالته هذه تحقق رقمه، فيُحفظ له واتساب محققاً دون سؤال الكاشير.
                // تعذر الحفظ لا يمنع دخوله البيع.
                try
                {
                    if (await customers.NeedsWhatsAppConfirmAsync(customerId, phone, cancellationToken))
                    {
                        await verification.ReadAsync(id, cancellationToken);
                        await customers.LinkVerifiedPhoneAsync(caller.UserId, customerId, id, cancellationToken);
                    }
                }
                catch (CustomerMasterException)
                {
                }

                return Results.Ok(new { status = "Customer", customerId, phoneE164 = phone });
            }

            await verification.ReadAsync(id, cancellationToken);
            return Results.Ok(new { status = "Unknown", phoneE164 = phone, verificationId = id });
        }
        catch (CustomerMasterException exception)
        {
            return Fail(exception);
        }
    }

    private static async Task<IResult> WhatsAppNumbersAsync(HttpContext http, AuthService auth, PermissionService permissions, CustomerMasterService customers, Guid id, CancellationToken cancellationToken)
    {
        var caller = await RequireAnyAsync(http, auth, permissions, [PermissionCodes.CustomersView, PermissionCodes.CustomersCreate, PermissionCodes.CustomersManage], cancellationToken);
        if (caller.Result is not null) return caller.Result;
        return Results.Ok(await customers.ListWhatsAppNumbersAsync(id, cancellationToken));
    }

    private static async Task<IResult> AddWhatsAppNumberAsync(HttpContext http, AuthService auth, PermissionService permissions, CustomerMasterService customers, Guid id, CustomerWhatsAppNumberBody? request, CancellationToken cancellationToken)
    {
        var caller = await RequireAsync(http, auth, permissions, PermissionCodes.CustomersManage, cancellationToken);
        if (caller.Result is not null) return caller.Result;
        try
        {
            return Results.Ok(await customers.AddWhatsAppNumberAsync(caller.UserId, id, request?.Phone, request?.CountryCode, cancellationToken));
        }
        catch (CustomerMasterException exception)
        {
            return Fail(exception);
        }
    }

    private static async Task<IResult> RemoveWhatsAppNumberAsync(HttpContext http, AuthService auth, PermissionService permissions, CustomerMasterService customers, Guid id, long numberId, CancellationToken cancellationToken)
    {
        var caller = await RequireAsync(http, auth, permissions, PermissionCodes.CustomersManage, cancellationToken);
        if (caller.Result is not null) return caller.Result;
        try
        {
            return Results.Ok(await customers.RemoveWhatsAppNumberAsync(caller.UserId, id, numberId, cancellationToken));
        }
        catch (CustomerMasterException exception)
        {
            return Fail(exception);
        }
    }

    /// <summary>مهلة انتظار الرسالة التي تطلبها الشاشة: أقصر من مهلة الموقع، كي يجيب البرنامج قبل أن يملّ المتصفح.</summary>
    private static int WhatsAppWait(int? wait) => Math.Clamp(wait ?? 0, 0, 6);

    /// <summary>
    /// رمز OTP من تطبيق VELLPOS على هاتف زبون بلا إنترنت (المالك 25 ديسمبر 2026): يُعرف به رقمه، فيدخل البيع كأنه أرسل رسالة واتساب.
    /// التحقق على هذا الجهاز وحده، فيعمل والمحل بلا إنترنت أيضاً.
    /// </summary>
    private static async Task<IResult> EnterWhatsAppOtpAsync(HttpContext http, AuthService auth, PermissionService permissions, WhatsAppCustomerVerification verification, CustomerMasterService customers, XtraPOS.Api.Membership.MembershipCodeSecrets secrets, WhatsAppOtpGuard guard, WhatsAppOtpBody? request, CancellationToken cancellationToken)
    {
        var caller = await RequireAnyAsync(http, auth, permissions, WhatsAppEntryPermissions, cancellationToken);
        if (caller.Result is not null) return caller.Result;
        if (WhatsAppAppOtp.Normalize(request?.Code) is not string code) return Results.BadRequest(new { message = "اكتب الخانات الست الظاهرة في تطبيق الزبون." });
        var now = DateTime.UtcNow;
        if (guard.Blocked(caller.UserId, now)) return Results.Json(new { message = "محاولات كثيرة خاطئة. انتظر خمس دقائق، أو ابحث عن الزبون برقمه." }, statusCode: StatusCodes.Status429TooManyRequests);
        try
        {
            var business = await verification.BusinessAsync(cancellationToken);
            if (secrets.Find(business) is not { } secret)
            {
                return Results.Json(new { message = "هذا الجهاز لم يستلم مفتاح الشركة بعد. افتح شاشة البيع مرة والإنترنت متاح، ثم حاول." }, statusCode: StatusCodes.Status503ServiceUnavailable);
            }

            var matches = WhatsAppAppOtp.Match(secret, code, await customers.MemberPhonesAsync(cancellationToken), now);
            if (matches.Count == 0)
            {
                guard.Wrong(caller.UserId, now);
                return Results.NotFound(new { message = "الرمز غير صحيح أو انتهت دقيقته، أو أن رقم الزبون غير مسجل عندنا." });
            }

            if (matches.Count > 1) return Results.Conflict(new { message = "انتظر حتى يتغير الرمز في هاتف الزبون، ثم اكتب الرمز الجديد." });
            var (phone, step) = matches[0];
            if (await customers.FindByWhatsAppAsync(WhatsAppAppOtp.E164(phone), cancellationToken) is not Guid customerId)
            {
                return Results.Conflict(new { message = "رقم هذا الهاتف مسجل لأكثر من زبون. ابحث عن الزبون برقمه أو اسمه." });
            }

            if (!guard.Use(business, phone, step, now)) return Results.Conflict(new { message = "هذا الرمز استُعمل. انتظر الرمز التالي في هاتف الزبون." });
            return Results.Ok(new { status = "Customer", customerId });
        }
        catch (CustomerMasterException exception)
        {
            return Fail(exception);
        }
    }

    private static async Task<IResult> LinkWhatsAppEntryAsync(HttpContext http, AuthService auth, PermissionService permissions, CustomerMasterService customers, Guid id, WhatsAppLinkBody? request, CancellationToken cancellationToken)
    {
        var caller = await RequireAnyAsync(http, auth, permissions, [PermissionCodes.CustomersCreate, PermissionCodes.CustomersManage], cancellationToken);
        if (caller.Result is not null) return caller.Result;
        if (request is null || request.CustomerId == Guid.Empty) return Results.BadRequest(new { message = "اختر الزبون." });
        try
        {
            return Results.Ok(await customers.LinkVerifiedPhoneAsync(caller.UserId, request.CustomerId, id, cancellationToken));
        }
        catch (CustomerMasterException exception)
        {
            return Fail(exception);
        }
    }

    private static async Task<IResult> SendVerificationAsync(
        HttpContext http,
        AuthService auth,
        PermissionService permissions,
        PhoneVerificationService verification,
        Guid id,
        CancellationToken cancellationToken)
    {
        var caller = await RequireAsync(http, auth, permissions, PermissionCodes.CustomersManage, cancellationToken);
        if (caller.Result is not null)
        {
            return caller.Result;
        }

        try
        {
            return Results.Ok(await verification.SendAsync(id, cancellationToken));
        }
        catch (CustomerMasterException exception)
        {
            return Fail(exception);
        }
    }

    private static async Task<IResult> VerifyPhoneAsync(
        HttpContext http,
        AuthService auth,
        PermissionService permissions,
        PhoneVerificationService verification,
        Guid id,
        PhoneVerifyBody? request,
        CancellationToken cancellationToken)
    {
        var caller = await RequireAsync(http, auth, permissions, PermissionCodes.CustomersManage, cancellationToken);
        if (caller.Result is not null)
        {
            return caller.Result;
        }

        try
        {
            await verification.VerifyAsync(id, request?.VerificationId ?? Guid.Empty, request?.Otp, cancellationToken);
            return Results.Ok(new { status = "Verified" });
        }
        catch (CustomerMasterException exception)
        {
            return Fail(exception);
        }
    }

    private static async Task<IResult> ListSpecialPricesAsync(
        HttpContext http,
        AuthService auth,
        PermissionService permissions,
        CustomerItemSpecialPriceService prices,
        Guid id,
        CancellationToken cancellationToken)
    {
        var caller = await RequireAsync(http, auth, permissions, PermissionCodes.CustomersView, cancellationToken);
        if (caller.Result is not null)
        {
            return caller.Result;
        }

        try
        {
            return Results.Ok(await prices.ListAsync(id, cancellationToken));
        }
        catch (CustomerMasterException exception)
        {
            return Fail(exception);
        }
    }

    private static Task<IResult> SaveSpecialPriceAsync(
        HttpContext http,
        AuthService auth,
        PermissionService permissions,
        CustomerItemSpecialPriceService prices,
        Guid id,
        CustomerItemSpecialPriceRequest? request,
        CancellationToken cancellationToken)
    {
        return WriteSpecialPriceAsync(http, auth, permissions, prices, id, null, request, cancellationToken);
    }

    private static Task<IResult> UpdateSpecialPriceAsync(
        HttpContext http,
        AuthService auth,
        PermissionService permissions,
        CustomerItemSpecialPriceService prices,
        Guid id,
        Guid priceId,
        CustomerItemSpecialPriceRequest? request,
        CancellationToken cancellationToken)
    {
        return WriteSpecialPriceAsync(http, auth, permissions, prices, id, priceId, request, cancellationToken);
    }

    private static async Task<IResult> WriteSpecialPriceAsync(
        HttpContext http,
        AuthService auth,
        PermissionService permissions,
        CustomerItemSpecialPriceService prices,
        Guid id,
        Guid? priceId,
        CustomerItemSpecialPriceRequest? request,
        CancellationToken cancellationToken)
    {
        var caller = await RequireAsync(http, auth, permissions, PermissionCodes.CustomersManage, cancellationToken);
        if (caller.Result is not null)
        {
            return caller.Result;
        }

        try
        {
            return Results.Ok(await prices.SaveAsync(caller.UserId, id, priceId, request, cancellationToken));
        }
        catch (CustomerMasterException exception)
        {
            return Fail(exception);
        }
    }

    private static IResult Fail(CustomerMasterException exception)
    {
        return Results.Json(new { message = exception.Message }, statusCode: exception.StatusCode);
    }

    private static async Task<IResult> ReadCreditPolicyAsync(HttpContext http, AuthService auth, PermissionService permissions, CreditPolicyService policies, Guid id, CancellationToken cancellationToken)
    {
        var caller = await RequireAnyAsync(http, auth, permissions, CreditPolicyPermissions, cancellationToken);
        if (caller.Result is not null)
        {
            return caller.Result;
        }

        try
        {
            var policy = await policies.ReadAsync(id, cancellationToken);
            return Results.Ok(policy);
        }
        catch (CreditPolicyException exception) when (exception.Code == "CENTRAL_UNAVAILABLE")
        {
            return Results.Json(new { code = exception.Code, message = exception.Message }, statusCode: StatusCodes.Status503ServiceUnavailable);
        }
    }

    private static async Task<IResult> SaveCreditPolicyAsync(HttpContext http, AuthService auth, PermissionService permissions, CreditPolicyService policies, Guid id, CreditPolicyBody? request, CancellationToken cancellationToken)
    {
        var caller = await RequireAnyAsync(http, auth, permissions, CreditPolicyPermissions, cancellationToken);
        if (caller.Result is not null || request is null)
        {
            return caller.Result ?? Results.BadRequest(new { message = "بيانات الائتمان غير مكتملة." });
        }

        CreditPolicyView current;
        try
        {
            current = await policies.ReadAsync(id, cancellationToken);
        }
        catch (CreditPolicyException exception) when (exception.Code == "CENTRAL_UNAVAILABLE")
        {
            return Results.Json(new { code = exception.Code, message = exception.Message }, statusCode: StatusCodes.Status503ServiceUnavailable);
        }
        var manage = await permissions.HasPermissionAsync(caller.UserId, PermissionCodes.CreditManageLimit, cancellationToken);
        var suspend = await permissions.HasPermissionAsync(caller.UserId, PermissionCodes.CreditSuspend, cancellationToken);
        var administer = await permissions.HasPermissionAsync(caller.UserId, PermissionCodes.SystemAdminister, cancellationToken);
        var write = new CreditPolicyWrite(request.CreditEnabled, request.CreditLimit, request.PaymentTermDays, request.CreditStatus ?? "Inactive", request.RowVersion, request.Reason);
        var denial = CreditPolicyService.Denial(manage, suspend, administer, current, write);
        if (denial is not null)
        {
            return Results.Json(new { message = denial }, statusCode: StatusCodes.Status403Forbidden);
        }

        try
        {
            var actor = await auth.GetPosDeviceContextAsync(http, cancellationToken);
            return Results.Ok(await policies.SaveAsync(id, caller.UserId, actor?.BranchId, write, cancellationToken));
        }
        catch (CreditPolicyException exception)
        {
            var status = exception.Code == "CREDIT_CONFLICT" ? StatusCodes.Status409Conflict : StatusCodes.Status400BadRequest;
            return Results.Json(new { code = exception.Code, message = exception.Message }, statusCode: status);
        }
    }

    private static readonly string[] CreditPolicyPermissions = [PermissionCodes.CreditView, PermissionCodes.CreditManageLimit, PermissionCodes.CreditSuspend];

    private sealed class CreditPolicyBody
    {
        public bool CreditEnabled { get; init; }
        public decimal CreditLimit { get; init; }
        public int PaymentTermDays { get; init; }
        public string? CreditStatus { get; init; }
        public string? RowVersion { get; init; }
        public string? Reason { get; init; }
    }

    private static async Task<(IResult? Result, Guid UserId)> RequireAsync(
        HttpContext http,
        AuthService auth,
        PermissionService permissions,
        string permission,
        CancellationToken cancellationToken)
    {
        var current = await auth.GetCurrentAsync(http, cancellationToken);
        if (current is null || current.MustChangePassword)
        {
            return (Results.Unauthorized(), Guid.Empty);
        }

        if (!await permissions.HasPermissionAsync(current.UserId, permission, cancellationToken))
        {
            return (Results.Forbid(), Guid.Empty);
        }

        return (null, current.UserId);
    }

    private static async Task<(IResult? Result, Guid UserId)> RequireAnyAsync(
        HttpContext http,
        AuthService auth,
        PermissionService permissions,
        IReadOnlyList<string> accepted,
        CancellationToken cancellationToken)
    {
        var current = await auth.GetCurrentAsync(http, cancellationToken);
        if (current is null || current.MustChangePassword)
        {
            return (Results.Unauthorized(), Guid.Empty);
        }

        foreach (var permission in accepted)
        {
            if (await permissions.HasPermissionAsync(current.UserId, permission, cancellationToken))
            {
                return (null, current.UserId);
            }
        }

        return (Results.Forbid(), Guid.Empty);
    }

    private sealed class RegistrationSendBody
    {
        public string? CustomerNumber { get; set; }
        public string? DestinationE164 { get; set; }
    }

    private sealed class RegistrationVerifyBody
    {
        public Guid? VerificationId { get; set; }
        public string? DestinationE164 { get; set; }
        public string? Otp { get; set; }
    }

    private sealed class ActivationBody
    {
        public bool IsActive { get; set; }
        public string? RowVersion { get; set; }
    }

    private sealed class PhoneVerifyBody
    {
        public Guid VerificationId { get; set; }
        public string? Otp { get; set; }
    }
}
