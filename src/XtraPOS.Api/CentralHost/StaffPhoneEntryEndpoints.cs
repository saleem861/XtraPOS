using Microsoft.Data.SqlClient;
using XtraPOS.Api.Customers;
using XtraPOS.Api.Platform;
using XtraPOS.Api.Security;

namespace XtraPOS.Api.CentralHost;

/// <summary>
/// دخول الموظف برقم موبايله (StaffPhoneEntries): هاتف جديد يُربط بشركته وفرعه بلا رقم ترخيص ولا مدير، ثم يدخل بدوره وصلاحياته.
/// هاتف مربوط يدخل مباشرة. مدير النظام يكتب كلمة مروره أيضاً، فلا يكفي أن يُخدع برسالة.
/// </summary>
public static partial class CentralHostEndpoints
{
    private const string StaffEntryUnavailable = "الدخول برسالة واتساب غير متاح الآن.";

    public sealed class StaffEntryBody
    {
        public string? Phone { get; set; }
    }

    public sealed class StaffEntryCheckBody
    {
        /// <summary>هاتف مربوط: يكفيه وصول الرسالة، ولا يُبحث له عن شركة.</summary>
        public bool Linked { get; set; }
    }

    public sealed class StaffLoginBody
    {
        public Guid EntryId { get; set; }
        public string? Password { get; set; }
    }

    private static void MapStaffPhoneEntry(RouteGroupBuilder group)
    {
        group.MapPost("/staff-entry", StartStaffEntry);
        group.MapPost("/staff-entry/{id:guid}", CheckStaffEntryAsync);
        group.MapPost("/auth/login/whatsapp", StaffLoginAsync);
    }

    private static bool StaffEntryAvailable(HttpContext http) =>
        http.RequestServices.GetService<CompanyCentralResolver>() is { Enabled: true }
        && http.RequestServices.GetService<StaffPhoneEntries>() is not null
        && WhatsAppInboundOptions.Read(http.RequestServices.GetRequiredService<IConfiguration>()).Available;

    /// <summary>لا يقول إن كان الرقم لموظف: يُعرف ذلك بعد وصول الرسالة من صاحبه فقط.</summary>
    private static IResult StartStaffEntry(StaffEntryBody? body, HttpContext http)
    {
        if (!StaffEntryAvailable(http)) return Problem(StaffEntryUnavailable, StatusCodes.Status404NotFound);
        if (WhatsAppAppOtp.LocalPhone(body?.Phone) is not { } phone) return Problem("اكتب رقم الموبايل كاملاً، مثل 0591234567.");
        var number = WhatsAppInboundOptions.Read(http.RequestServices.GetRequiredService<IConfiguration>()).BusinessNumber!;
        var started = http.RequestServices.GetRequiredService<StaffPhoneEntries>()
            .Start(phone, number, http.Connection.RemoteIpAddress?.ToString(), DateTime.UtcNow);
        return started is null
            ? Problem("طلبات دخول كثيرة الآن. حاول بعد عشر دقائق.", StatusCodes.Status429TooManyRequests)
            : Results.Ok(new { id = started.Id, link = started.Link, expiresAt = started.ExpiresAtUtc });
    }

    private static async Task<IResult> CheckStaffEntryAsync(Guid id, StaffEntryCheckBody? body, HttpContext http, CancellationToken cancellationToken)
    {
        if (!StaffEntryAvailable(http)) return Problem(StaffEntryUnavailable, StatusCodes.Status404NotFound);
        var entries = http.RequestServices.GetRequiredService<StaffPhoneEntries>();
        http.Response.Headers.CacheControl = "no-store";
        if (entries.Read(id, DateTime.UtcNow) is not { } entry) return Problem(StaffPhoneEntries.Expired, StatusCodes.Status410Gone);
        if (entry.Status != "Verified") return Results.Ok(new { status = entry.Status, companies = Array.Empty<object>() });
        if (body?.Linked == true) return Results.Ok(new { status = "Ready", companies = Array.Empty<object>() });
        return await GuardAsync(async () =>
        {
            var companies = (IReadOnlyList<object>)await entries.OnceAsync(id, async () => await StaffCompaniesAsync(http, entry.Phone, cancellationToken));
            return Results.Ok(new { status = companies.Count == 0 ? "Unknown" : "Ready", companies });
        });
    }

    /// <summary>كل شركة فيها موظف فعال بهذا الموبايل، مع رمز ربط لفروعه المسموحة وحدها.</summary>
    private static async Task<IReadOnlyList<object>> StaffCompaniesAsync(HttpContext http, string phone, CancellationToken cancellationToken)
    {
        var resolver = http.RequestServices.GetRequiredService<CompanyCentralResolver>();
        var pairings = http.RequestServices.GetRequiredService<CentralHostPairings>();
        var failed = false;
        var found = new List<object>();
        foreach (var company in await resolver.CentralCompaniesAsync(cancellationToken))
        {
            try
            {
                await using var central = new SqlConnection(
                    new SqlConnectionStringBuilder(company.Central.BuildConnectionString(company.Central.DatabaseName)) { ConnectTimeout = 6 }.ConnectionString);
                await central.OpenAsync(cancellationToken);
                if (await StaffPhones.FindAsync(central, phone, cancellationToken) is not { } userId) continue;
                var admin = (await CentralHostIdentity.PermissionsAsync(central, userId, cancellationToken))
                    .Contains(PermissionCodes.SystemAdminister, StringComparer.Ordinal);
                var branches = await CentralHostIdentity.BranchesForAsync(central, userId, admin, cancellationToken);
                if (branches.Count == 0) continue;
                found.Add(new
                {
                    companyName = company.CompanyName,
                    joinCode = CompanyCentralResolver.IssueFollowerTicket(company.CompanyId),
                    pairingToken = pairings.Issue(userId, admin, company.CompanyId, phoneOnly: true),
                    nextPosNumber = await CentralHostIdentity.SuggestPosNumberAsync(central, cancellationToken),
                    branches = branches.Select(branch => new
                    {
                        branchId = branch.BranchId,
                        branchName = branch.BranchName,
                        businessName = branch.BusinessDisplayName ?? branch.BusinessName,
                    }).ToArray(),
                });
            }
            catch (SqlException)
            {
                failed = true;
            }
        }

        // مركز لم يرد وقد يكون موظفه هذا: يُعاد السؤال بدل «الرقم غير مسجل».
        if (found.Count == 0 && failed) throw new CentralHostException(CentralHostIdentity.CentralUnavailable, StatusCodes.Status503ServiceUnavailable);
        return found;
    }

    private static async Task<IResult> StaffLoginAsync(
        StaffLoginBody? body,
        HttpContext http,
        CentralHostIdentity identity,
        CentralHostThrottle throttle,
        CancellationToken cancellationToken)
    {
        if (!StaffEntryAvailable(http)) return Problem(StaffEntryUnavailable, StatusCodes.Status404NotFound);
        var entries = http.RequestServices.GetRequiredService<StaffPhoneEntries>();
        var id = body?.EntryId ?? Guid.Empty;
        if (entries.Read(id, DateTime.UtcNow) is not { Status: "Verified" } entry) return Problem(StaffPhoneEntries.Expired, StatusCodes.Status410Gone);
        return await GuardAsync(async () =>
        {
            await using var central = await identity.OpenAsync(cancellationToken);
            var device = await CentralHostIdentity.ReadDeviceAsync(central, http.Request, cancellationToken);
            if (device is null && await CentralHostIdentity.IsStoppedAsync(central, http.Request, cancellationToken))
            {
                return Problem(CentralHostIdentity.StoppedByAdmin, StatusCodes.Status423Locked);
            }

            if (device is null) return Problem(AuthService.DeviceMessage, StatusCodes.Status401Unauthorized);
            var user = await StaffPhones.FindAsync(central, entry.Phone, cancellationToken) is { } userId
                ? await CentralHostIdentity.ReadUserAsync(central, userId, cancellationToken)
                : null;
            if (user is null) return Problem("هذا الرقم غير مسجل لموظف فعال في هذه الشركة.", StatusCodes.Status403Forbidden);
            var permissions = await CentralHostIdentity.PermissionsAsync(central, user.UserId, cancellationToken);
            if (!await CentralHostIdentity.HasBranchAccessAsync(central, user.UserId, device.BranchId, permissions, cancellationToken))
            {
                return Problem("ليس لك صلاحية على فرع هذا الجهاز.", StatusCodes.Status403Forbidden);
            }

            if (user.MustChangePassword)
            {
                return Problem("يجب تغيير كلمة المرور أولاً من جهاز الفرع، ثم الدخول من الموبايل.", StatusCodes.Status409Conflict);
            }

            if (permissions.Contains(PermissionCodes.SystemAdminister, StringComparer.Ordinal))
            {
                if (string.IsNullOrEmpty(body!.Password)) return Results.Ok(new { passwordNeeded = true });
                var key = CentralHostThrottle.Key(user.Username, http.Connection.RemoteIpAddress?.ToString());
                var now = DateTime.UtcNow;
                if (throttle.IsBlocked(key, now)) return Problem(AuthService.LockedMessage, StatusCodes.Status429TooManyRequests);
                if ((await identity.VerifyAsync(central, user.Username, body.Password, cancellationToken))?.UserId != user.UserId)
                {
                    throttle.Fail(key, now);
                    return Problem("كلمة المرور غير صحيحة.", StatusCodes.Status401Unauthorized);
                }

                throttle.Succeed(key);
            }

            await ClaimSlotAsync(http, device, cancellationToken);
            if (!entries.Use(id)) return Problem(StaffPhoneEntries.Expired, StatusCodes.Status410Gone);
            await identity.SignInAsync(http, user, device);
            await CentralHostIdentity.RecordLoginAsync(central, device.DeviceId, user.UserId, cancellationToken);
            return Results.Ok(new { user = await CentralHostIdentity.ProfileAsync(central, user, device, permissions, cancellationToken) });
        });
    }
}
