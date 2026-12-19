using XtraPOS.Api.Inventory;
using XtraPOS.Api.Security;

namespace XtraPOS.Api.Endpoints;

/// <summary>
/// «الجرد» من شاشة البيع. كل نقطة تتحقق من الصلاحية على الخادم:
/// Inventory.Count للجرد، وInventory.Review لرؤية الكمية المفترضة والفارق (الجرد أعمى لمن لا يملكها).
/// </summary>
public static class InventoryEndpoints
{
    public const string CountPermission = "Inventory.Count";
    public const string ReviewPermission = "Inventory.Review";

    public static void MapInventoryEndpoints(this WebApplication app)
    {
        var group = app.MapGroup("/api/inventory");
        group.MapGet("/branches", BranchesAsync);
        group.MapGet("/branch-locations", BranchLocationsAsync);
        group.MapPut("/branch-locations/{branchId:guid}", SaveBranchLocationAsync);
        group.MapGet("/secret-items", SecretItemsAsync);
        group.MapPut("/secret-items", SaveSecretItemsAsync);
        group.MapGet("/secret-items/alerts", SecretItemAlertsAsync);
        group.MapGet("/configuration", ConfigurationAsync);
        group.MapGet("/sessions/open", OpenAsync);
        group.MapPost("/sessions", StartAsync);
        group.MapGet("/sessions/{sessionId:guid}/items", ItemsAsync);
        group.MapGet("/sessions/{sessionId:guid}/lookup", LookupAsync);
        group.MapPut("/sessions/{sessionId:guid}/count", CountAsync);
        group.MapPut("/sessions/{sessionId:guid}/counts", CountsAsync);
        group.MapPost("/sessions/{sessionId:guid}/finalize", FinalizeAsync);
    }

    /// <summary>ملاحظة المالك: الجرد لا يُقيَّد بالفرع الحالي. فرع الجهاز أولاً، ثم فروع المركز.</summary>
    private static async Task<IResult> BranchesAsync(HttpContext http, AuthService auth, PermissionService permissions, InventoryCountService inventory, CancellationToken cancellationToken)
    {
        var caller = await CallerAsync(http, auth, permissions, cancellationToken);
        if (caller.Result is not null) return caller.Result;
        return await RunAsync(() => inventory.BranchesAsync(caller.Context!, cancellationToken));
    }

    /// <summary>«تحديد المواقع»: يقرؤها من يجرد (للتحذير) ومن يضبطها. كل الفروع النشطة مع المخزن.</summary>
    private static async Task<IResult> BranchLocationsAsync(HttpContext http, AuthService auth, BranchLocationService locations, CancellationToken cancellationToken)
    {
        var current = await auth.GetCurrentAsync(http, cancellationToken);
        if (current is null || current.MustChangePassword) return Results.Unauthorized();
        var context = await auth.GetPosDeviceContextAsync(http, cancellationToken);
        if (context is null) return Results.Unauthorized();
        return await RunAsync(() => locations.ListAsync(context, cancellationToken));
    }

    /// <summary>حفظ موقع فرع: المدير والمشرف (Devices.ConfigureCurrent) ومدير النظام. خط عرض وطول فارغان = حذف الموقع.</summary>
    private static async Task<IResult> SaveBranchLocationAsync(Guid branchId, LocationBody? body, HttpContext http, AuthService auth, PermissionService permissions, BranchLocationService locations, CancellationToken cancellationToken)
    {
        var current = await auth.GetCurrentAsync(http, cancellationToken);
        if (current is null || current.MustChangePassword) return Results.Unauthorized();
        if (!await permissions.HasPermissionAsync(current.UserId, PermissionCodes.DevicesConfigureCurrent, cancellationToken))
        {
            return Results.Json(new { message = "تحديد مواقع الفروع للمدير والمشرف فقط." }, statusCode: StatusCodes.Status403Forbidden);
        }

        var context = await auth.GetPosDeviceContextAsync(http, cancellationToken);
        if (context is null) return Results.Unauthorized();
        return await RunAsync(() => locations.SaveAsync(context, branchId, body?.Latitude, body?.Longitude, cancellationToken));
    }

    /// <summary>«تحديد جرد الأصناف السرية»: لمن يملك «تحديد جرد» (Inventory.Define).</summary>
    private static async Task<IResult> SecretItemsAsync(HttpContext http, AuthService auth, PermissionService permissions, SecretItemsService secrets, CancellationToken cancellationToken)
    {
        var context = await DefinerAsync(http, auth, permissions, cancellationToken);
        if (context.Result is not null) return context.Result;
        return await RunAsync(() => secrets.GetAsync(context.Context!, cancellationToken));
    }

    private static async Task<IResult> SaveSecretItemsAsync(SecretItemsService.SaveRequest? body, HttpContext http, AuthService auth, PermissionService permissions, SecretItemsService secrets, CancellationToken cancellationToken)
    {
        var context = await DefinerAsync(http, auth, permissions, cancellationToken);
        if (context.Result is not null) return context.Result;
        return await RunAsync(() => secrets.SaveAsync(context.Context!, body ?? new(), cancellationToken));
    }

    /// <summary>إنذار الأصناف السرية في الهيدر: لكل مستخدم مسجّل (فرعه، أو كل الفروع لنقطة المخزن).</summary>
    private static async Task<IResult> SecretItemAlertsAsync(HttpContext http, AuthService auth, SecretItemsService secrets, CancellationToken cancellationToken)
    {
        var current = await auth.GetCurrentAsync(http, cancellationToken);
        if (current is null || current.MustChangePassword) return Results.Unauthorized();
        var context = await auth.GetPosDeviceContextAsync(http, cancellationToken);
        if (context is null) return Results.Unauthorized();
        return await RunAsync(() => secrets.AlertsAsync(context, cancellationToken));
    }

    private static async Task<(IResult? Result, PosDeviceContext? Context)> DefinerAsync(HttpContext http, AuthService auth, PermissionService permissions, CancellationToken cancellationToken)
    {
        var current = await auth.GetCurrentAsync(http, cancellationToken);
        if (current is null || current.MustChangePassword) return (Results.Unauthorized(), null);
        var codes = await permissions.GetPermissionCodesAsync(current.UserId, cancellationToken);
        if (!codes.Contains(PermissionCodes.SystemAdminister) && !codes.Contains("Inventory.Define"))
        {
            return (Results.Json(new { message = "تحديد الأصناف السرية لمن يملك صلاحية «تحديد جرد»." }, statusCode: StatusCodes.Status403Forbidden), null);
        }

        var context = await auth.GetPosDeviceContextAsync(http, cancellationToken);
        return context is null ? (Results.Unauthorized(), null) : (null, context);
    }

    private static async Task<IResult> ConfigurationAsync(Guid? branchId, HttpContext http, AuthService auth, PermissionService permissions, InventoryCountService inventory, CancellationToken cancellationToken)
    {
        var caller = await CallerAsync(http, auth, permissions, cancellationToken);
        if (caller.Result is not null) return caller.Result;
        return await RunAsync(() => inventory.ConfigurationAsync(cancellationToken, caller.Context, branchId));
    }

    private static async Task<IResult> OpenAsync(string? type, string? pages, Guid? customInventoryId, Guid? branchId, HttpContext http, AuthService auth, PermissionService permissions, InventoryCountService inventory, CancellationToken cancellationToken)
    {
        var caller = await CallerAsync(http, auth, permissions, cancellationToken);
        if (caller.Result is not null) return caller.Result;
        return await RunAsync(() => inventory.FindOpenAsync(caller.Context!, type, ParsePages(pages), customInventoryId, cancellationToken, branchId));
    }

    private static async Task<IResult> StartAsync(StartBody? body, HttpContext http, AuthService auth, PermissionService permissions, InventoryCountService inventory, CancellationToken cancellationToken)
    {
        var caller = await CallerAsync(http, auth, permissions, cancellationToken);
        if (caller.Result is not null) return caller.Result;
        if (body is null) return Results.Json(new { message = "الطلب فارغ." }, statusCode: StatusCodes.Status400BadRequest);
        return await RunAsync(() => inventory.StartAsync(caller.Context!, body.InventoryType, body.Pages, body.CustomInventoryId, body.ReplaceOpen, cancellationToken, body.BranchId));
    }

    private static async Task<IResult> ItemsAsync(Guid sessionId, Guid? branchId, HttpContext http, AuthService auth, PermissionService permissions, InventoryCountService inventory, CancellationToken cancellationToken)
    {
        var caller = await CallerAsync(http, auth, permissions, cancellationToken);
        if (caller.Result is not null) return caller.Result;
        return await RunAsync(() => inventory.ItemsAsync(caller.Context!, sessionId, caller.CanReview, cancellationToken, branchId));
    }

    private static async Task<IResult> LookupAsync(Guid sessionId, string? code, Guid? branchId, HttpContext http, AuthService auth, PermissionService permissions, InventoryCountService inventory, CancellationToken cancellationToken)
    {
        var caller = await CallerAsync(http, auth, permissions, cancellationToken);
        if (caller.Result is not null) return caller.Result;
        return await RunAsync(() => inventory.LookupAsync(caller.Context!, sessionId, code, cancellationToken, branchId));
    }

    private static async Task<IResult> CountAsync(Guid sessionId, CountBody? body, HttpContext http, AuthService auth, PermissionService permissions, InventoryCountService inventory, CancellationToken cancellationToken)
    {
        var caller = await CallerAsync(http, auth, permissions, cancellationToken);
        if (caller.Result is not null) return caller.Result;
        if (body?.ItemId is not Guid itemId) return Results.Json(new { message = "يرجى اختيار الصنف." }, statusCode: StatusCodes.Status400BadRequest);
        return await RunAsync(() => inventory.SaveCountAsync(caller.Context!, sessionId, itemId, body.Quantity, caller.CanReview, cancellationToken, body.BranchId));
    }

    /// <summary>حفظ دفعة من العدّ في طلب واحد (ملاحظة المالك: الحفظ في الخلفية وبسرعة).</summary>
    private static async Task<IResult> CountsAsync(Guid sessionId, CountsBody? body, HttpContext http, AuthService auth, PermissionService permissions, InventoryCountService inventory, CancellationToken cancellationToken)
    {
        var caller = await CallerAsync(http, auth, permissions, cancellationToken);
        if (caller.Result is not null) return caller.Result;
        var lines = (body?.Items ?? [])
            .Where(line => line.ItemId is Guid id && id != Guid.Empty)
            .Select(line => (line.ItemId!.Value, line.Quantity))
            .ToList();
        return await RunAsync(() => inventory.SaveCountsAsync(caller.Context!, sessionId, lines, caller.CanReview, cancellationToken, body?.BranchId));
    }

    private static async Task<IResult> FinalizeAsync(Guid sessionId, Guid? branchId, FinalizeBody? body, HttpContext http, AuthService auth, PermissionService permissions, InventoryCountService inventory, CancellationToken cancellationToken)
    {
        var caller = await CallerAsync(http, auth, permissions, cancellationToken);
        if (caller.Result is not null) return caller.Result;
        var lines = (body?.Items ?? [])
            .Where(line => line.ItemId is Guid id && id != Guid.Empty)
            .Select(line => (line.ItemId!.Value, line.Quantity))
            .ToList();
        return await RunAsync(() => inventory.FinalizeAsync(caller.Context!, sessionId, lines, cancellationToken, body?.BranchId ?? branchId));
    }

    public static IReadOnlyList<int> ParsePages(string? pages) =>
        string.IsNullOrWhiteSpace(pages)
            ? []
            : pages.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Select(part => int.TryParse(part, out var page) ? page : -1)
                .ToArray();

    private static async Task<IResult> RunAsync(Func<Task<object>> action)
    {
        try
        {
            return Results.Ok(await action());
        }
        catch (InventoryException exception)
        {
            return Results.Json(new { message = exception.Message }, statusCode: exception.StatusCode);
        }
        catch (XtraPOS.Api.Catalog.StockPostingException)
        {
            return Results.Json(new { message = "تعذر تثبيت الجرد. لم يتغير أي رصيد." }, statusCode: StatusCodes.Status409Conflict);
        }
    }

    private static async Task<(IResult? Result, PosDeviceContext? Context, bool CanReview)> CallerAsync(
        HttpContext http,
        AuthService auth,
        PermissionService permissions,
        CancellationToken cancellationToken)
    {
        var current = await auth.GetCurrentAsync(http, cancellationToken);
        if (current is null || current.MustChangePassword) return (Results.Unauthorized(), null, false);
        var codes = await permissions.GetPermissionCodesAsync(current.UserId, cancellationToken);
        bool Has(string code) => codes.Contains(PermissionCodes.SystemAdminister) || codes.Contains(code);
        if (!Has(CountPermission))
        {
            return (Results.Json(new { message = "ليست لديك صلاحية الجرد." }, statusCode: StatusCodes.Status403Forbidden), null, false);
        }

        var context = await auth.GetPosDeviceContextAsync(http, cancellationToken);
        return context is null ? (Results.Unauthorized(), null, false) : (null, context, Has(ReviewPermission));
    }

    private sealed class LocationBody
    {
        public decimal? Latitude { get; set; }
        public decimal? Longitude { get; set; }
    }

    private sealed class StartBody
    {
        public string? InventoryType { get; set; }
        public List<int>? Pages { get; set; }
        public Guid? CustomInventoryId { get; set; }
        public bool ReplaceOpen { get; set; }
        public Guid? BranchId { get; set; }
    }

    private sealed class CountsBody
    {
        public List<CountBody>? Items { get; set; }
        public Guid? BranchId { get; set; }
    }

    private sealed class FinalizeBody
    {
        public List<CountBody>? Items { get; set; }
        public Guid? BranchId { get; set; }
    }

    private sealed class CountBody
    {
        public Guid? ItemId { get; set; }
        public decimal? Quantity { get; set; }
        public Guid? BranchId { get; set; }
    }
}
