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
        /// <summary>true: اشتراك مدفوع بالأعداد المطلوبة، يعمل فوراً ثم تُفحص الحوالة.</summary>
        public bool Buy { get; set; }
        /// <summary>true: أجهزة أو نقاط تُضاف لاشتراك يعمل، عن أيامه الباقية.</summary>
        public bool Add { get; set; }
        /// <summary>محل من محلات صاحب الرقم. فارغ: محله الوحيد.</summary>
        public Guid? ShopId { get; set; }
        /// <summary>true: محل جديد لمن له محل على الرقم نفسه.</summary>
        public bool Another { get; set; }
        /// <summary>أسماء نقاط البيع في محل جديد.</summary>
        public string[]? PointNames { get; set; }
    }

    public sealed class CloudOpenBody
    {
        public string? Platform { get; set; }
        public Guid BranchId { get; set; }
        /// <summary>محل من محلات صاحب الرقم، أو محل سجّله صاحبه موظفاً. فارغ: محله الوحيد.</summary>
        public Guid? ShopId { get; set; }
        /// <summary>الأجهزة مكتملة: هذا الجهاز يأخذ مكان جهاز آخر لصاحب المحل.</summary>
        public Guid? ReplaceDeviceId { get; set; }
    }

    public sealed record CloudPointBody(Guid BranchId, string? Name, Guid? ShopId = null);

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
        group.MapGet("/account", (HttpContext http, CloudService cloud, CancellationToken cancellationToken) => CloudAccountAsync(http, cloud, Task.FromResult, cancellationToken));
        group.MapPost("/account/order", (CloudShopBody body, HttpContext http, CloudService cloud, CancellationToken cancellationToken) =>
            CloudAccountAsync(http, cloud, account => cloud.OrderAsync(account, body.Points, body.Devices, AddressOf(http), cancellationToken, body.Add), cancellationToken));
        group.MapPost("/account/branch", (CloudPointBody body, HttpContext http, CloudService cloud, CancellationToken cancellationToken) =>
            CloudAccountAsync(http, cloud, async account =>
            {
                await cloud.RenameBranchOfDeviceAsync(account, Guid.Parse(http.Request.Headers["X-Device-Id"].ToString()), body.Name, cancellationToken);
                return account;
            }, cancellationToken));
        group.MapGet("/entries/{id:guid}/points", (Guid id, Guid? shopId, HttpContext http, CloudService cloud, CancellationToken cancellationToken) => CloudPointsAsync(id, shopId, null, http, cloud, cancellationToken));
        group.MapPost("/entries/{id:guid}/points", (Guid id, CloudPointBody body, HttpContext http, CloudService cloud, CancellationToken cancellationToken) => CloudPointsAsync(id, body.ShopId, body, http, cloud, cancellationToken));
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
        vendor.MapPost("/orders/{orderId:guid}/reject", (Guid orderId, HttpContext http, CloudService cloud, CancellationToken cancellationToken) =>
            VendorAsync(http, async vendorId => Results.Ok((await cloud.RejectClaimAsync(orderId, vendorId, AddressOf(http), cancellationToken)).View)));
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

    /// <summary>
    /// «تفعيل الاشتراك» من داخل البرنامج (المالك 30 ديسمبر 2026): مدير المحل على جهازه، بلا رسالة واتساب.
    /// المحل من الجهاز المربوط نفسه، لا من المتصفح.
    /// </summary>
    private static Task<IResult> CloudAccountAsync(HttpContext http, CloudService cloud, Func<CloudAccount, Task<CloudAccount>> work, CancellationToken cancellationToken) => CloudGuardAsync(async () =>
    {
        http.Response.Headers.CacheControl = "no-store";
        var identity = http.RequestServices.GetRequiredService<CentralHostIdentity>();
        if (await identity.GetCurrentAsync(http, cancellationToken) is not { } user) return Problem("سجّل الدخول أولاً.", StatusCodes.Status401Unauthorized);
        if (!user.Permissions.Contains(PermissionCodes.SystemAdminister, StringComparer.Ordinal)) return Problem("الاشتراك لمدير المحل فقط.", StatusCodes.Status403Forbidden);
        if (!Guid.TryParse(http.Request.Headers["X-Device-Id"], out var deviceId) || await cloud.ByDeviceAsync(deviceId, cancellationToken) is not { } account)
        {
            return Problem("هذا الجهاز ليس لمحل سحابي.", StatusCodes.Status404NotFound);
        }

        account = await work(account);
        var links = http.RequestServices.GetRequiredService<CloudWhatsAppLinks>();
        return Results.Ok(new
        {
            shop = account.View,
            pricePerDevice = CloudRules.PricePerDevice,
            maxCount = CloudRules.MaxDevices,
            transferText = await cloud.TransferTextAsync(cancellationToken),
            receiptLink = ReceiptLink(account, links),
            cancelLink = CancelLink(account, await cloud.ShopsOfAsync(account.Phone, cancellationToken), links),
        });
    });

    /// <summary>من له أكثر من محل: رسالة الإلغاء فيها رقم المحل بترتيب واتساب نفسه.</summary>
    private static string? CancelLink(CloudAccount account, IReadOnlyList<CloudAccount> shops, CloudWhatsAppLinks links)
    {
        var ready = shops.Where(shop => shop.CompanyId is not null).Select(shop => shop.AccountId).ToList();
        return links.For(CloudRules.ConfirmCancelText + (ready.Count > 1 ? $" {ready.IndexOf(account.AccountId) + 1}" : ""));
    }

    private static string? ReceiptLink(CloudAccount? account, CloudWhatsAppLinks links) =>
        links.For((account?.View.Order?.Number ?? account?.View.Claim?.Number) is int number ? $"إشعار تحويل الطلب رقم {number}" : "");

    /// <summary>محل صاحب الرقم: المختار، أو الوحيد. null: لا محل، أو أكثر من محل ولم يُختر.</summary>
    private static CloudAccount? Chosen(IReadOnlyList<CloudAccount> shops, Guid? shopId) =>
        shopId is Guid id ? shops.FirstOrDefault(shop => shop.AccountId == id) : shops.Count == 1 ? shops[0] : null;

    private static async Task<IResult> ReadCloudEntryAsync(Guid id, bool? wait, HttpContext http, CloudEntries entries, CloudService cloud, CloudWhatsAppLinks links, CancellationToken cancellationToken)
    {
        http.Response.Headers.CacheControl = "no-store";
        var entry = await entries.WaitAsync(id, wait == true ? TimeSpan.FromSeconds(CloudEntries.MaxWaitSeconds) : TimeSpan.Zero, cancellationToken);
        if (entry is null) return Problem("انتهت المهلة. أرسل رسالة جديدة.", StatusCodes.Status410Gone);
        if (entry.Phone is null) return Results.Ok(new { status = entry.Status });
        return await CloudGuardAsync(async () => Results.Ok(await CloudViewAsync(null, entry.Phone, cloud, links, cancellationToken)));
    }

    /// <param name="account">المحل الذي يُعمل عليه. فارغ: محله الوحيد، وإلا يختار من القائمة.</param>
    private static async Task<object> CloudViewAsync(CloudAccount? account, string phone, CloudService cloud, CloudWhatsAppLinks links, CancellationToken cancellationToken)
    {
        var shops = await cloud.ShopsOfAsync(phone, cancellationToken);
        var ready = shops.Where(shop => shop.CompanyId is not null).ToList();
        // الرقم نفسه قد يكون صاحب محل وموظفاً عند غيره.
        var staffOf = await cloud.WorkplacesAsync(phone, cancellationToken);
        object[] owned = [.. ready.Select(shop => new
        {
            shopId = shop.AccountId,
            shop = shop.View,
            cancelLink = CancelLink(shop, ready, links),
            receiptLink = ReceiptLink(shop, links),
        })];
        account ??= staffOf.Count == 0 ? Chosen(shops, null) : null;
        return new
        {
            status = "Verified",
            phone,
            // معرّف المنشأة نفسه: تعرف به الصفحة إن كان الجهاز مربوطاً بمحل آخر.
            shopId = account?.AccountId,
            shop = account?.View,
            shops = owned,
            staffOf = staffOf.Select(item => new { shopId = item.ShopId, shopName = item.ShopName, owner = item.Owner }).ToArray(),
            transferText = await cloud.TransferTextAsync(cancellationToken),
        };
    }

    private static Task<IResult> CreateCloudShopAsync(Guid id, CloudShopBody? body, HttpContext http, CloudService cloud, CloudWhatsAppLinks links, CancellationToken cancellationToken) =>
        CloudEntryAsync(id, http, async (phone, e164) =>
        {
            if (body is null) return Problem("بيانات المحل ناقصة.");
            if (body.Buy && CloudRules.CountsProblem(body.Points, body.Devices) is { } problem) return Problem(problem);
            if (CloudRules.PointNamesProblem(body.PointNames) is { } nameProblem) return Problem(nameProblem);
            var account = await cloud.CreateAsync(phone, e164, body.ShopName, AddressOf(http), cancellationToken, body.Another);
            if (body.Buy) account = await cloud.OrderAsync(account, body.Points, body.Devices, AddressOf(http), cancellationToken);
            if (body.PointNames is { Length: > 0 } names) await cloud.NamePointsAsync(account, names, cancellationToken);
            return Results.Ok(await CloudViewAsync(account, phone, cloud, links, cancellationToken));
        });

    private static Task<IResult> OrderCloudAsync(Guid id, CloudShopBody? body, HttpContext http, CloudService cloud, CloudWhatsAppLinks links, CancellationToken cancellationToken) =>
        CloudEntryAsync(id, http, async (phone, _) =>
        {
            if (body is null || Chosen(await cloud.ShopsOfAsync(phone, cancellationToken), body.ShopId) is not { } account) return Problem("لا يوجد محل لهذا الرقم.", StatusCodes.Status404NotFound);
            account = await cloud.OrderAsync(account, body.Points, body.Devices, AddressOf(http), cancellationToken, body.Add);
            return Results.Ok(await CloudViewAsync(account, phone, cloud, links, cancellationToken));
        });

    /// <summary>فروع المحل، ومع body تسمية أحدها.</summary>
    private static Task<IResult> CloudPointsAsync(Guid id, Guid? shopId, CloudPointBody? body, HttpContext http, CloudService cloud, CancellationToken cancellationToken) =>
        CloudEntryAsync(id, http, async (phone, _) =>
        {
            if (Chosen(await cloud.ShopsOfAsync(phone, cancellationToken), shopId) is not { CompanyId: not null } account) return Problem("لا يوجد محل لهذا الرقم.", StatusCodes.Status404NotFound);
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
            var place = Chosen(await cloud.ShopsOfAsync(phone, cancellationToken), body?.ShopId) is { } own
                ? own.CompanyId is Guid ownCompany ? new CloudWorkplace(own.AccountId, ownCompany, own.View.ShopName, own.OwnerUserId, true, own) : null
                : body?.ShopId is Guid shopId
                    ? (await cloud.WorkplacesAsync(phone, cancellationToken)).FirstOrDefault(item => item.ShopId == shopId)
                    : null;
            if (place is null) return Problem("لا يوجد محل لهذا الرقم.", StatusCodes.Status404NotFound);
            var userId = place.UserId;
            var staff = !place.Owner;
            // شركة قديمة: رسالة الموظف تربط الموبايل فقط، كما في ربطها من شاشتها؛ والحاسوب لصاحبها.
            if (place.Account is null && staff && CentralHostRules.IsComputer(CentralHostRules.NormalizePlatform(body?.Platform)))
            {
                return Problem("ربط الحاسوب بهذه الشركة لصاحبها. ادخل من هاتفك، أو اطلب منه ربط هذا الحاسوب.", StatusCodes.Status403Forbidden);
            }

            var company = await companies.ForCompanyAsync(place.CompanyId, cancellationToken);
            if (place.Account is not null) await cloud.SyncPointsAsync(place.Account, cancellationToken);
            await using var central = new SqlConnection(company.Central.BuildConnectionString(company.Central.DatabaseName));
            await central.OpenAsync(cancellationToken);
            var user = await CentralHostIdentity.ReadUserAsync(central, userId, cancellationToken);
            if (user is null) return Problem("هذا الحساب موقوف في «إدارة المستخدمين».", StatusCodes.Status403Forbidden);
            if (place.Account is null && staff && user.MustChangePassword)
            {
                return Problem("يجب تغيير كلمة المرور أولاً من جهاز الفرع، ثم الدخول من الموبايل.", StatusCodes.Status409Conflict);
            }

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
                else if (place.PointNumber is int ownPoint && !CentralHostRules.IsComputer(platform)
                    && (await FollowerRelink.ListAsync(central, branches, userId, false, cancellationToken)).FirstOrDefault(point => point.PosNumber == ownPoint && !point.Computer) is { } ownPhone)
                {
                    // «اذا اخترت عالم المدخن بختار تلقائي موبايل د.» (المالك 31 ديسمبر 2026).
                    replaced = ownPhone;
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

                // يُسأل عن الفرع دائماً، ولو كان واحداً (المالك 30 ديسمبر 2026).
                var branch = branches.FirstOrDefault(item => item.BranchId == (replaced?.BranchId ?? body?.BranchId));
                if (branch is null)
                {
                    var unused = await UnusedBranchesAsync(central, cancellationToken);
                    return Results.Ok(new
                    {
                        canRename = !staff && place.Account is not null,
                        branches = branches.Select(item => new { branchId = item.BranchId, branchName = item.BranchName, isNew = unused.Contains(item.BranchId) }).ToArray(),
                    });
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
            if (!staff) replies.Add(new CloudReply(e164, $"{place.ShopName} مفتوح الآن على «{device.DeviceName}». إن لم تكن أنت، أوقفه من «أجهزة الشركة»."));
            return Results.Ok(new { session = SessionView(device, token), user = await CentralHostIdentity.ProfileAsync(central, user, device, permissions, cancellationToken) });
        });

    /// <summary>فروع لم يعمل عليها جهاز بعد ولا بضاعة فيها: «غير معد حتى الآن» (المالك 31 ديسمبر 2026).</summary>
    private static async Task<HashSet<Guid>> UnusedBranchesAsync(SqlConnection central, CancellationToken cancellationToken)
    {
        await using var command = new SqlCommand(
            """
            SELECT branch.BranchID FROM dbo.Branches AS branch
            WHERE NOT EXISTS (SELECT 1 FROM dbo.CentralMobileDevices AS device WHERE device.BranchID = branch.BranchID)
              AND NOT EXISTS (SELECT 1 FROM dbo.BranchStockSnapshots AS stock WHERE stock.BranchID = branch.BranchID AND stock.OnHandQuantity <> 0);
            """,
            central);
        var unused = new HashSet<Guid>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken)) unused.Add(reader.GetGuid(0));
        return unused;
    }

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
            ? Results.Ok(new { state = view.State, daysLeft = view.DaysLeft, until = view.Until, waiting = view.Order is not null, claimed = view.Claim is not null })
            : Results.NoContent());
}
