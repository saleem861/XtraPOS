using System.Data;
using Microsoft.Data.SqlClient;
using XtraPOS.Api.Cloud;
using XtraPOS.Api.Customers;
using XtraPOS.Api.Platform;
using XtraPOS.Api.Security;

namespace XtraPOS.Api.CentralHost;

/// <summary>
/// «افتح محلك» على الموقع العام (المالك 30 ديسمبر 2026): رقم الهاتف وحده برسالة واتساب، ثم الأعداد، ثم يعمل الجهاز جهازاً تابعاً.
/// المعرّف السري للدخول في المتصفح؛ كل طلب بعد التحقق يقرأ الرقم منه، لا من المتصفح.
/// </summary>
public static partial class CentralHostEndpoints
{
    public sealed class CloudShopBody
    {
        public string? ShopName { get; set; }
        public int Points { get; set; } = 1;
        public int Devices { get; set; } = 1;
        /// <summary>true: اشتراك مدفوع، فيُفتح طلب بالأعداد. المحل يعمل بحدود التجربة حتى يصل المبلغ.</summary>
        public bool Buy { get; set; }
        /// <summary>true: أجهزة أو نقاط تُضاف لاشتراك يعمل، عن أيامه الباقية.</summary>
        public bool Add { get; set; }
    }

    public sealed class CloudOpenBody
    {
        public string? Platform { get; set; }
        public Guid BranchId { get; set; }
        /// <summary>موظف سجّله صاحب هذا المحل. فارغ: صاحب المحل نفسه.</summary>
        public Guid? ShopId { get; set; }
        /// <summary>الأجهزة مكتملة: هذا الجهاز يأخذ مكان جهاز آخر لصاحب المحل.</summary>
        public Guid? ReplaceDeviceId { get; set; }
    }

    public sealed record CloudPointBody(Guid BranchId, string? Name);

    public sealed record CloudTransferBody(string? Text);

    public static void MapCloudEndpoints(this WebApplication app)
    {
        var group = app.MapGroup("/api/cloud");
        group.MapGet("/status", async (CloudHosting hosting, CancellationToken cancellationToken) => Results.Ok(new
        {
            available = hosting.Enabled,
            newShops = await hosting.AvailableAsync(cancellationToken),
            pricePerDevice = CloudRules.PricePerDevice,
            trialDays = CloudRules.TrialDays,
            maxCount = CloudRules.MaxDevices,
        }));
        group.MapPost("/entries", StartCloudEntry);
        group.MapGet("/entries/{id:guid}", ReadCloudEntryAsync);
        group.MapPost("/entries/{id:guid}/shop", CreateCloudShopAsync);
        group.MapPost("/entries/{id:guid}/order", OrderCloudAsync);
        group.MapPost("/entries/{id:guid}/open", OpenCloudShopAsync);
        group.MapGet("/entries/{id:guid}/points", (Guid id, HttpContext http, CloudService cloud, CancellationToken cancellationToken) => CloudPointsAsync(id, null, http, cloud, cancellationToken));
        group.MapPost("/entries/{id:guid}/points", (Guid id, CloudPointBody body, HttpContext http, CloudService cloud, CancellationToken cancellationToken) => CloudPointsAsync(id, body, http, cloud, cancellationToken));
        group.MapGet("/notice", CloudNoticeAsync);

        var vendor = app.MapGroup("/api/vendor/cloud");
        vendor.MapGet("/", (HttpContext http, CloudService cloud, CloudHosting hosting, CloudSender sender, CancellationToken cancellationToken) =>
            VendorAsync(http, async _ => Results.Ok(new
            {
                available = await hosting.AvailableAsync(cancellationToken),
                canReply = sender.IsConfigured,
                transferText = await cloud.TransferTextAsync(cancellationToken),
                shops = await cloud.AllAsync(cancellationToken),
            })));
        vendor.MapPut("/transfer-text", (CloudTransferBody body, HttpContext http, CloudService cloud, CancellationToken cancellationToken) =>
            VendorAsync(http, async _ =>
            {
                await cloud.SaveTransferTextAsync(body.Text, cancellationToken);
                return Results.NoContent();
            }));
        vendor.MapPut("/shops/{accountId:guid}", (Guid accountId, CloudShopEdit body, HttpContext http, CloudService cloud, CancellationToken cancellationToken) =>
            VendorAsync(http, async _ => Results.Ok((await cloud.EditAsync(accountId, body, AddressOf(http), cancellationToken)).View)));
        vendor.MapPost("/orders/{orderId:guid}/paid", (Guid orderId, HttpContext http, CloudService cloud, CancellationToken cancellationToken) =>
            VendorAsync(http, async vendorId => Results.Ok((await cloud.ConfirmPaidAsync(orderId, vendorId, AddressOf(http), cancellationToken)).View)));
        vendor.MapPost("/orders/{orderId:guid}/drop", (Guid orderId, HttpContext http, CloudService cloud, CancellationToken cancellationToken) =>
            VendorAsync(http, async _ =>
            {
                await cloud.DropOrderAsync(orderId, cancellationToken);
                return Results.NoContent();
            }));
    }

    private static string? AddressOf(HttpContext http) => http.Connection.RemoteIpAddress?.ToString();

    private static async Task<IResult> VendorAsync(HttpContext http, Func<Guid, Task<IResult>> action) =>
        await VendorService.CurrentVendorAsync(http) is Guid vendorId
            ? await CloudGuardAsync(() => action(vendorId))
            : Problem("يرجى تسجيل دخول البائع.", StatusCodes.Status401Unauthorized);

    private static Task<IResult> CloudGuardAsync(Func<Task<IResult>> work) => GuardAsync(async () =>
    {
        try
        {
            return await work();
        }
        catch (PlatformException exception)
        {
            return Problem(exception.Message, exception.Status);
        }
    });

    private static IResult StartCloudEntry(HttpContext http, CloudHosting hosting, CloudEntries entries, IConfiguration configuration)
    {
        if (!hosting.Enabled) return Problem(CloudService.Unavailable, StatusCodes.Status404NotFound);
        var number = WhatsAppInboundOptions.Read(configuration).BusinessNumber!;
        return entries.Start(number, AddressOf(http), DateTime.UtcNow) is { } started
            ? Results.Ok(new { id = started.Id, link = started.Link, expiresAt = started.ExpiresAtUtc })
            : Problem("طلبات كثيرة الآن. حاول بعد عشر دقائق.", StatusCodes.Status429TooManyRequests);
    }

    /// <summary>كل ما بعد التحقق: الرقم من الدخول نفسه.</summary>
    private static Task<IResult> CloudEntryAsync(Guid id, HttpContext http, Func<string, string, Task<IResult>> work)
    {
        http.Response.Headers.CacheControl = "no-store";
        return http.RequestServices.GetRequiredService<CloudEntries>().Read(id, DateTime.UtcNow) is { Phone: { } phone, PhoneE164: { } e164 }
            ? CloudGuardAsync(() => work(phone, e164))
            : Task.FromResult(Problem("انتهت المهلة. أرسل رسالة جديدة.", StatusCodes.Status410Gone));
    }

    private static async Task<IResult> ReadCloudEntryAsync(Guid id, bool? wait, HttpContext http, CloudEntries entries, CloudService cloud, CloudWhatsAppLinks links, CancellationToken cancellationToken)
    {
        http.Response.Headers.CacheControl = "no-store";
        var entry = await entries.WaitAsync(id, wait == true ? TimeSpan.FromSeconds(CloudEntries.MaxWaitSeconds) : TimeSpan.Zero, cancellationToken);
        if (entry is null) return Problem("انتهت المهلة. أرسل رسالة جديدة.", StatusCodes.Status410Gone);
        if (entry.Phone is null) return Results.Ok(new { status = entry.Status });
        return await CloudGuardAsync(async () => Results.Ok(await CloudViewAsync(await cloud.ByPhoneAsync(entry.Phone, cancellationToken), entry.Phone, cloud, links, cancellationToken)));
    }

    private static async Task<object> CloudViewAsync(CloudAccount? account, string phone, CloudService cloud, CloudWhatsAppLinks links, CancellationToken cancellationToken) => new
    {
        status = "Verified",
        phone,
        // معرّف المنشأة نفسه: تعرف به الصفحة إن كان الجهاز مربوطاً بمحل آخر.
        shopId = account?.AccountId,
        shop = account?.View,
        // رقم بلا محل قد يكون موظفاً سجّله صاحب محل: يُفتح له محله بدل محل جديد.
        staffOf = account is not null
            ? []
            : (await cloud.StaffOfAsync(phone, cancellationToken)).Select(item => new { shopId = item.Account.AccountId, shopName = item.Account.View.ShopName }).ToArray(),
        transferText = account?.View.Order is null ? null : await cloud.TransferTextAsync(cancellationToken),
        cancelLink = links.For(CloudRules.ConfirmCancelText),
        receiptLink = links.For(account?.View.Order is { } order ? $"إشعار تحويل الطلب رقم {order.Number}" : ""),
    };

    private static Task<IResult> CreateCloudShopAsync(Guid id, CloudShopBody? body, HttpContext http, CloudService cloud, CloudWhatsAppLinks links, CancellationToken cancellationToken) =>
        CloudEntryAsync(id, http, async (phone, e164) =>
        {
            if (body is null) return Problem("بيانات المحل ناقصة.");
            if (body.Buy && CloudRules.CountsProblem(body.Points, body.Devices) is { } problem) return Problem(problem);
            var account = await cloud.CreateAsync(phone, e164, body.ShopName, AddressOf(http), cancellationToken);
            if (body.Buy) account = await cloud.OrderAsync(account, body.Points, body.Devices, AddressOf(http), cancellationToken);
            return Results.Ok(await CloudViewAsync(account, phone, cloud, links, cancellationToken));
        });

    private static Task<IResult> OrderCloudAsync(Guid id, CloudShopBody? body, HttpContext http, CloudService cloud, CloudWhatsAppLinks links, CancellationToken cancellationToken) =>
        CloudEntryAsync(id, http, async (phone, _) =>
        {
            if (body is null || await cloud.ByPhoneAsync(phone, cancellationToken) is not { } account) return Problem("لا يوجد محل لهذا الرقم.", StatusCodes.Status404NotFound);
            account = await cloud.OrderAsync(account, body.Points, body.Devices, AddressOf(http), cancellationToken, body.Add);
            return Results.Ok(await CloudViewAsync(account, phone, cloud, links, cancellationToken));
        });

    /// <summary>فروع المحل، ومع body تسمية أحدها.</summary>
    private static Task<IResult> CloudPointsAsync(Guid id, CloudPointBody? body, HttpContext http, CloudService cloud, CancellationToken cancellationToken) =>
        CloudEntryAsync(id, http, async (phone, _) =>
        {
            if (await cloud.ByPhoneAsync(phone, cancellationToken) is not { CompanyId: not null } account) return Problem("لا يوجد محل لهذا الرقم.", StatusCodes.Status404NotFound);
            if (body is not null) await cloud.RenamePointAsync(account, body.BranchId, body.Name, cancellationToken);
            return Results.Ok(new { points = (await cloud.PointsAsync(account, cancellationToken)).Select(point => new { branchId = point.BranchId, branchName = point.Name }).ToArray() });
        });

    /// <summary>
    /// يفتح المحل على هذا الجهاز ويُدخل صاحبه. جهاز مربوط بالمحل يدخل كما هو؛ وغيره يُسجَّل نقطة تابعة جديدة.
    /// أكثر من فرع ولم يُختر ← تُعاد الفروع. الأجهزة مكتملة ← تُعاد أجهزة المحل ليأخذ مكان أحدها.
    /// </summary>
    private static Task<IResult> OpenCloudShopAsync(Guid id, CloudOpenBody? body, HttpContext http, CentralHostIdentity identity, CompanyCentralResolver companies, CloudService cloud, CloudReplies replies, CancellationToken cancellationToken) =>
        CloudEntryAsync(id, http, async (phone, e164) =>
        {
            var (account, userId) = body?.ShopId is Guid shopId
                ? (await cloud.StaffOfAsync(phone, cancellationToken)).FirstOrDefault(item => item.Account.AccountId == shopId)
                : await cloud.ByPhoneAsync(phone, cancellationToken) is { } own ? (own, own.OwnerUserId) : default;
            if (account is not { CompanyId: { } companyId }) return Problem("لا يوجد محل لهذا الرقم.", StatusCodes.Status404NotFound);
            var staff = userId != account.OwnerUserId;
            var company = await companies.ForCompanyAsync(companyId, cancellationToken);
            await cloud.SyncPointsAsync(account, cancellationToken);
            await using var central = new SqlConnection(company.Central.BuildConnectionString(company.Central.DatabaseName));
            await central.OpenAsync(cancellationToken);
            var user = await CentralHostIdentity.ReadUserAsync(central, userId, cancellationToken);
            if (user is null) return Problem("هذا الحساب موقوف في «إدارة المستخدمين».", StatusCodes.Status403Forbidden);

            var permissions = await CentralHostIdentity.PermissionsAsync(central, userId, cancellationToken);
            var admin = !staff || permissions.Contains(PermissionCodes.SystemAdminister, StringComparer.Ordinal);
            var token = http.Request.Headers["X-Device-Token"].ToString();
            var device = await CentralHostIdentity.ReadDeviceAsync(central, http.Request, cancellationToken);
            if (device is null)
            {
                var platform = CentralHostRules.NormalizePlatform(body?.Platform);
                var branches = await CentralHostIdentity.BranchesForAsync(central, userId, admin, cancellationToken);
                if (branches.Count == 0) return Problem("لم يحدد لك صاحب المحل فرعاً. اطلب منه تحديده في «إدارة المستخدمين».", StatusCodes.Status403Forbidden);
                PreviousPoint? replaced = null;
                if (body?.ReplaceDeviceId is Guid replace)
                {
                    replaced = (await FollowerRelink.ListAsync(central, branches, userId, staff, cancellationToken)).FirstOrDefault(point => point.DeviceId == replace);
                    if (replaced is null) return Problem(FollowerRelink.TakenBack, StatusCodes.Status409Conflict);
                }
                else
                {
                    try
                    {
                        await companies.EnsureDeviceRoomAsync(company, cancellationToken);
                    }
                    catch (CentralHostException exception) when (exception.Status == StatusCodes.Status409Conflict)
                    {
                        var points = await FollowerRelink.ListAsync(central, branches, userId, staff, cancellationToken);
                        // الموظف لا يُخرج جهاز غيره؛ يرجع إلى جهازه هو أو يطلب من صاحب المحل.
                        if (staff && points.Count == 0) return Problem("اكتمل عدد أجهزة المحل. اطلب من صاحبه إضافة جهاز برسالة واتساب «جهاز جديد».", StatusCodes.Status409Conflict);
                        return Results.Ok(new { full = true, points = FollowerRelink.View(points) });
                    }
                }

                var branch = branches.Count == 1 ? branches[0] : branches.FirstOrDefault(item => item.BranchId == (replaced?.BranchId ?? body?.BranchId));
                if (branch is null)
                {
                    return Results.Ok(new { branches = branches.Select(item => new { branchId = item.BranchId, branchName = item.BranchName }).ToArray() });
                }

                if (replaced is not null && replaced.Computer == CentralHostRules.IsComputer(platform))
                {
                    // جهاز من النوع نفسه: يأخذ النقطة برقمها واسمها وحركاتها.
                    (device, token) = await FollowerRelink.ReturnAsync(central, branches, replaced.DeviceId, userId, staff, platform, cancellationToken);
                }
                else
                {
                    if (replaced is not null) await StopReplacedAsync(central, companies, company, replaced, cancellationToken);
                    var number = await CentralHostIdentity.SuggestPosNumberAsync(central, cancellationToken);
                    (device, token) = await CentralHostIdentity.RegisterAsync(
                        central, branch, CentralHostRules.IsComputer(platform) ? $"نقطة {number}" : $"موبايل {number}", platform, user.UserId, cancellationToken, number);
                }

                await companies.RegisterPhoneAsync(company, device, AddressOf(http), cancellationToken, CentralHostRules.IsComputer(platform) ? "Computer" : "Phone");
            }
            else if (!await CentralHostIdentity.HasBranchAccessAsync(central, userId, device.BranchId, permissions, cancellationToken))
            {
                return Problem($"هذا الجهاز يعمل على «{device.BranchName}»، وصاحب المحل حدد لك فرعاً آخر.", StatusCodes.Status403Forbidden);
            }

            await companies.ClaimSlotAsync(device.DeviceId, AddressOf(http), cancellationToken);
            if (!http.RequestServices.GetRequiredService<CloudEntries>().Use(id)) return Problem("انتهت المهلة. أرسل رسالة جديدة.", StatusCodes.Status410Gone);
            FollowerDeviceCookie.Save(http, device.DeviceId, token);
            // مدير غير صاحب المحل: الرسالة تربط الجهاز، ثم يكتب كلمة مروره كأي مدير.
            if (staff && admin) return Results.Ok(new { session = SessionView(device, token) });
            await identity.SignInAsync(http, user, device);
            await CentralHostIdentity.RecordLoginAsync(central, device.DeviceId, user.UserId, cancellationToken);
            // من فُتح محله من جهاز لا يعرفه يعلم بذلك فوراً.
            if (!staff) replies.Add(new CloudReply(e164, $"{account.View.ShopName} مفتوح الآن على «{device.DeviceName}». إن لم تكن أنت، أوقفه من «أجهزة الشركة»."));
            return Results.Ok(new { session = SessionView(device, token), user = await CentralHostIdentity.ProfileAsync(central, user, device, permissions, cancellationToken) });
        });

    private static async Task StopReplacedAsync(SqlConnection central, CompanyCentralResolver companies, CompanyCentral company, PreviousPoint point, CancellationToken cancellationToken)
    {
        await using (var stop = new SqlCommand(
            """
            UPDATE dbo.CentralMobileDevices SET IsActive = 0 WHERE DeviceID = @device;
            DELETE FROM dbo.CentralPosRegistry WHERE DeviceID = @device AND PosNumber = @number;
            """,
            central))
        {
            stop.Parameters.Add("@device", SqlDbType.UniqueIdentifier).Value = point.DeviceId;
            stop.Parameters.Add("@number", SqlDbType.Int).Value = point.PosNumber;
            await stop.ExecuteNonQueryAsync(cancellationToken);
        }

        await companies.SyncSlotsAsync(company.CompanyId, cancellationToken, force: true);
    }

    /// <summary>هل الجهاز لمحل سحابي (فشاشة الدخول تعرض الدخول بواتساب)، وما بقي له. 204: شركة غير سحابية.</summary>
    private static Task<IResult> CloudNoticeAsync(HttpContext http, CloudService cloud, CancellationToken cancellationToken) => CloudGuardAsync(async () =>
        Guid.TryParse(http.Request.Headers["X-Device-Id"], out var deviceId) && (await cloud.ByDeviceAsync(deviceId, cancellationToken))?.View is { } view
            ? Results.Ok(new { state = view.State, daysLeft = view.DaysLeft, until = view.Until, waiting = view.Order is not null })
            : Results.NoContent());
}
