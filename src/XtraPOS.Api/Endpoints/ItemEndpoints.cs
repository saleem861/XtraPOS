using XtraPOS.Api.Catalog;
using XtraPOS.Api.Security;

namespace XtraPOS.Api.Endpoints;

public static class ItemEndpoints
{
    public static void MapItemEndpoints(this WebApplication app)
    {
        var group = app.MapGroup("/api/items");
        group.MapGet("", ListAsync);
        group.MapGet("/{id:guid}", DetailAsync);
        group.MapGet("/{id:guid}/prices", PricesAsync);
        group.MapGet("/{id:guid}/units", UnitsAsync);
        group.MapGet("/{id:guid}/inventory", InventoryAsync);
        group.MapGet("/{id:guid}/stock-movements", MovementsAsync);
        group.MapGet("/{id:guid}/reorder", ReorderAsync);
        group.MapPut("/{id:guid}/reorder/lead-time", SaveLeadTimeAsync);
        group.MapGet("/{id:guid}/edit-form", EditFormAsync);
        group.MapGet("/{id:guid}/full", FullAsync);
        group.MapPut("/{id:guid}/full", UpdateFullAsync);
        group.MapGet("/{id:guid}/linked-units", LinkedUnitsAsync);
        group.MapPut("/{id:guid}/linked-units/prices", SaveLinkedUnitPricesAsync);
        group.MapGet("/{id:guid}/image", ImageAsync);
        group.MapPut("/{id:guid}/image", SaveImageAsync);
        group.MapDelete("/{id:guid}/image", DeleteImageAsync);
        group.MapGet("/create-setup", CreateSetupAsync);
        group.MapGet("/stock-branches", StockBranchesAsync);
        group.MapGet("/offline-snapshot", OfflineSnapshotAsync);
        group.MapPut("/{id:guid}/active", SetActiveAsync);
        group.MapGet("/next-number", NextNumberAsync);
        group.MapPost("", CreateAsync);
        group.MapPost("/attributes/{kind}", AddAttributeValueAsync);
        group.MapPut("/{id:guid}", UpdateMasterAsync);
        group.MapPut("/{id:guid}/units", UpdateUnitsAsync);
        group.MapPut("/{id:guid}/prices/default", UpdateDefaultPriceAsync);
        group.MapPut("/{id:guid}/prices/branch", UpdateBranchPriceAsync);
        group.MapPut("/{id:guid}/branch-state", UpdateBranchStateAsync);
        group.MapPost("/warehouse-cost", SetWarehouseCostAsync);
        group.MapPost("/warehouse-receipt", ReceiveWarehouseAsync);
    }

    private static async Task<IResult> SetWarehouseCostAsync(HttpContext http, AuthService auth, WarehouseCostService costs, WarehouseCostRequest? request, CancellationToken cancellationToken)
    {
        var caller = await RequireAdminAsync(http, auth, cancellationToken);
        if (caller is null || request is null || request.ItemId == Guid.Empty)
        {
            return Results.Unauthorized();
        }

        try
        {
            await costs.SetCostAsync(request.ItemId, request.UnitCost, caller.UserId, cancellationToken);
            return Results.Ok(new { unitCost = request.UnitCost });
        }
        catch (ItemEditException exception)
        {
            return Results.Json(new { message = exception.Message }, statusCode: exception.StatusCode);
        }
    }

    private static async Task<IResult> ReceiveWarehouseAsync(HttpContext http, AuthService auth, WarehouseCostService costs, WarehouseReceiptRequest? request, CancellationToken cancellationToken)
    {
        var caller = await RequireAdminAsync(http, auth, cancellationToken);
        if (caller is null || request is null || request.ItemId == Guid.Empty || request.Quantity <= 0)
        {
            return Results.BadRequest(new { message = "بيانات فاتورة المخزن غير مكتملة." });
        }

        try
        {
            var unitCost = await costs.ReceiveAsync(request.ItemId, request.Quantity, request.UnitCost, caller.UserId, cancellationToken);
            return Results.Ok(new { unitCost });
        }
        catch (ItemEditException exception)
        {
            return Results.Json(new { message = exception.Message }, statusCode: exception.StatusCode);
        }
    }

    private static async Task<IResult> NextNumberAsync(HttpContext http, AuthService auth, ItemEditService edits, long? after, CancellationToken cancellationToken)
    {
        var access = await RequireCreateAsync(http, auth, [PermissionCodes.ItemsCreate], cancellationToken);
        if (access.Result is not null)
        {
            return access.Result;
        }

        return await ExecuteAsync(async () => Results.Ok(new { itemNumber = await edits.NextNumberAsync(after, cancellationToken) }));
    }

    /// <summary>التكلفة للمدير والمشرف فقط: لا تُرسل لغيرهما أصلاً.</summary>
    private static bool CanSeeCost(CurrentUserResponse user) =>
        user.Permissions.Contains(PermissionCodes.SystemAdminister, StringComparer.Ordinal)
        || user.Roles.Any(role => role.RoleCode is RoleCodes.Admin or RoleCodes.Supervisor);

    private static async Task<IResult> FullAsync(HttpContext http, Guid id, AuthService auth, ItemEditService edits, CancellationToken cancellationToken)
    {
        var caller = await RequireViewAsync(http, auth, cancellationToken);
        if (caller.Result is not null)
        {
            return caller.Result;
        }

        var user = await auth.GetCurrentAsync(http, cancellationToken);
        if (user is null)
        {
            return Results.Unauthorized();
        }

        return await ExecuteAsync(async () =>
        {
            var view = await edits.ReadFullAsync(caller.Caller!, id, CanSeeCost(user), cancellationToken);
            return view is null ? Results.NotFound() : Results.Ok(view);
        });
    }

    private static async Task<IResult> UpdateFullAsync(
        HttpContext http,
        Guid id,
        AuthService auth,
        ItemEditService edits,
        UpdateItemFullRequest? request,
        CancellationToken cancellationToken)
    {
        var caller = await RequireViewAsync(http, auth, cancellationToken);
        if (caller.Result is not null)
        {
            return caller.Result;
        }

        var user = await auth.GetCurrentAsync(http, cancellationToken);
        if (user is null || request is null)
        {
            return request is null ? Results.BadRequest(new { message = "بيانات الصنف غير مكتملة." }) : Results.Unauthorized();
        }

        var name = string.IsNullOrWhiteSpace(user.FullName) ? user.DisplayName : user.FullName;
        return await ExecuteAsync(async () => Results.Ok(await edits.UpdateFullAsync(caller.Caller!, name, id, request, CanSeeCost(user), cancellationToken)));
    }

    private static async Task<IResult> LinkedUnitsAsync(HttpContext http, Guid id, AuthService auth, ItemEditService edits, CancellationToken cancellationToken)
    {
        var caller = await RequireViewAsync(http, auth, cancellationToken);
        if (caller.Result is not null)
        {
            return caller.Result;
        }

        var user = await auth.GetCurrentAsync(http, cancellationToken);
        return user is null
            ? Results.Unauthorized()
            : await ExecuteAsync(async () => Results.Ok(await edits.ReadLinkedUnitsAsync(caller.Caller!, id, CanSeeCost(user), cancellationToken)));
    }

    private static async Task<IResult> SaveLinkedUnitPricesAsync(HttpContext http, Guid id, AuthService auth, ItemEditService edits, SaveLinkedUnitPricesRequest? request, CancellationToken cancellationToken)
    {
        var caller = await RequireViewAsync(http, auth, cancellationToken);
        if (caller.Result is not null)
        {
            return caller.Result;
        }

        if (request is null)
        {
            return Results.BadRequest(new { message = "بيانات الأسعار غير مكتملة." });
        }

        return await ExecuteAsync(async () =>
        {
            await edits.SaveLinkedUnitPricesAsync(caller.Caller!, id, request, cancellationToken);
            return Results.NoContent();
        });
    }

    private static async Task<IResult> StockBranchesAsync(HttpContext http, AuthService auth, ItemEditService edits, CancellationToken cancellationToken)
    {
        var caller = await RequireViewAsync(http, auth, cancellationToken);
        if (caller.Result is not null)
        {
            return caller.Result;
        }

        return await ExecuteAsync(async () => Results.Ok(await edits.StockBranchesAsync(caller.Caller!, cancellationToken)));
    }

    /// <summary>«حذف» في الاستعراض = إيقاف الصنف (والموقوف: «إعادة»). للمدير أو صاحب Items.Deactivate.</summary>
    private static async Task<IResult> SetActiveAsync(
        HttpContext http,
        Guid id,
        AuthService auth,
        ItemEditService edits,
        SetItemActiveRequest? request,
        CancellationToken cancellationToken)
    {
        var access = await RequireCreateAsync(http, auth, [PermissionCodes.ItemsDeactivate], cancellationToken);
        if (access.Result is not null)
        {
            return access.Result;
        }

        if (request is null)
        {
            return Results.BadRequest(new { message = "الطلب فارغ." });
        }

        return await ExecuteAsync(async () =>
        {
            await edits.SetActiveAsync(access.Caller!, id, request.IsActive, cancellationToken);
            return Results.Ok(new { isActive = request.IsActive });
        });
    }

    /// <summary>
    /// قوائم الخصائص وأنواع الأسعار: تحتاجها «إضافة صنف» و«تفاصيل الصنف» معاً، فتكفيها صلاحية الاستعراض.
    /// (كانت تطلب Items.Create فتُغلق «تفاصيل الصنف» على المشرف والمستخدم.)
    /// </summary>
    private static async Task<IResult> CreateSetupAsync(HttpContext http, AuthService auth, ItemEditService edits, CancellationToken cancellationToken)
    {
        var access = await RequireViewAsync(http, auth, cancellationToken);
        if (access.Result is not null)
        {
            return access.Result;
        }

        return await ExecuteAsync(async () => Results.Ok(await edits.CreateSetupAsync(cancellationToken)));
    }

    private static async Task<IResult> CreateAsync(HttpContext http, AuthService auth, ItemEditService edits, CreateItemRequest? request, CancellationToken cancellationToken)
    {
        var access = await RequireCreateAsync(http, auth, [PermissionCodes.ItemsCreate], cancellationToken);
        if (access.Result is not null)
        {
            return access.Result;
        }

        if (request is null)
        {
            return Results.BadRequest(new { message = "بيانات الصنف غير مكتملة." });
        }

        return await ExecuteAsync(async () =>
        {
            var created = await edits.CreateAsync(access.Caller!, access.Name, request, cancellationToken);
            return created.Existing ? Results.Ok(created) : Results.Created($"/api/items/{created.ItemId}", created);
        });
    }

    private static async Task<IResult> AddAttributeValueAsync(
        HttpContext http,
        string kind,
        AuthService auth,
        ItemEditService edits,
        AddAttributeValueRequest? request,
        CancellationToken cancellationToken)
    {
        var access = await RequireCreateAsync(http, auth, [PermissionCodes.ItemsCreate, PermissionCodes.ItemsManageLists], cancellationToken);
        if (access.Result is not null)
        {
            return access.Result;
        }

        return await ExecuteAsync(async () => Results.Ok(await edits.AddAttributeValueAsync(access.Caller!, kind, request ?? new AddAttributeValueRequest(), cancellationToken)));
    }

    /// <summary>«إضافة صنف» للمدير أو لمن يملك Items.Create (وقوائم الخصائص لمن يملك Items.ManageLists أيضاً).</summary>
    private static async Task<(IResult? Result, CatalogCaller? Caller, string? Name)> RequireCreateAsync(
        HttpContext http,
        AuthService auth,
        IReadOnlyList<string> permissions,
        CancellationToken cancellationToken)
    {
        var current = await auth.GetCurrentAsync(http, cancellationToken);
        var caller = await auth.GetCatalogCallerAsync(http, cancellationToken);
        if (current is null || caller is null)
        {
            return (Results.Unauthorized(), null, null);
        }

        var allowed = current.Permissions.Contains(PermissionCodes.SystemAdminister, StringComparer.Ordinal)
            || permissions.Any(code => current.Permissions.Contains(code, StringComparer.Ordinal));
        if (!allowed)
        {
            return (Results.Json(new { message = "ليست لديك صلاحية هذا الإجراء على الأصناف." }, statusCode: StatusCodes.Status403Forbidden), null, null);
        }

        var name = string.IsNullOrWhiteSpace(current.FullName) ? current.DisplayName : current.FullName;
        return (null, caller, name);
    }

    private static async Task<CurrentUserResponse?> RequireAdminAsync(HttpContext http, AuthService auth, CancellationToken cancellationToken)
    {
        var current = await auth.GetCurrentAsync(http, cancellationToken);
        if (current is null || !current.Permissions.Contains(PermissionCodes.SystemAdminister, StringComparer.Ordinal))
        {
            return null;
        }

        return current;
    }

    /// <summary>نسخة الأصناف للجهاز التابع بلا اتصال: صفحات حتى 2000 صنف برقم الصنف (after)، لمن يرى الأصناف.</summary>
    private static async Task<IResult> OfflineSnapshotAsync(
        HttpContext http,
        AuthService auth,
        ItemCatalogService catalog,
        string? after,
        int? take,
        CancellationToken cancellationToken)
    {
        var caller = await RequireViewAsync(http, auth, cancellationToken);
        if (caller.Result is not null)
        {
            return caller.Result;
        }

        return Results.Ok(await catalog.OfflineSnapshotPageAsync(after, take ?? OfflineItemPage.MaxTake, caller.Caller!.BranchId, cancellationToken));
    }

    private static async Task<IResult> ListAsync(
        HttpContext http,
        AuthService auth,
        ItemCatalogService catalog,
        PricingResolver pricing,
        string? search,
        string? isActive,
        int? page,
        int? pageSize,
        string? sort,
        bool? resolvePrice,
        Guid? customerId,
        bool? exact,
        CancellationToken cancellationToken)
    {
        var caller = await RequireViewAsync(http, auth, cancellationToken);
        if (caller.Result is not null)
        {
            return caller.Result;
        }

        var result = await catalog.SearchPageAsync(
            search,
            ParseActivity(isActive),
            page ?? 1,
            pageSize is 25 or 50 or 100 ? pageSize.Value : 50,
            ParseSort(sort),
            exact == true,
            cancellationToken);
        if (resolvePrice == true)
        {
            var priced = new List<ItemListItem>(result.Items.Count);
            foreach (var item in result.Items)
            {
                decimal? resolved = null;
                try
                {
                    var price = await pricing.ResolveFixedPriceAsync(item.ItemId, customerId, cancellationToken);
                    resolved = price.ResolvedPrice;
                }
                catch (PricingException)
                {
                    resolved = null;
                }

                priced.Add(item with { ResolvedPrice = resolved });
            }

            result = result with { Items = priced };
        }

        return Results.Ok(result);
    }

    private static async Task<IResult> DetailAsync(
        HttpContext http,
        Guid id,
        AuthService auth,
        ItemCatalogService catalog,
        CancellationToken cancellationToken)
    {
        var caller = await RequireViewAsync(http, auth, cancellationToken);
        if (caller.Result is not null)
        {
            return caller.Result;
        }

        var item = await catalog.GetItemDetailAsync(id, cancellationToken);
        return item is null ? Results.NotFound() : Results.Ok(item);
    }

    private static async Task<IResult> ImageAsync(
        HttpContext http,
        Guid id,
        string? size,
        AuthService auth,
        ItemEditService edits,
        CancellationToken cancellationToken)
    {
        var caller = await RequireViewAsync(http, auth, cancellationToken);
        if (caller.Result is not null)
        {
            return caller.Result;
        }

        var image = await edits.ReadImageAsync(id, !string.Equals(size, "full", StringComparison.OrdinalIgnoreCase), cancellationToken);
        if (image is null)
        {
            return Results.NotFound();
        }

        var tag = $"\"{image.ContentHash}\"";
        if (string.Equals(http.Request.Headers.IfNoneMatch.ToString(), tag, StringComparison.Ordinal))
        {
            return Results.StatusCode(StatusCodes.Status304NotModified);
        }

        http.Response.Headers.ETag = tag;
        // no-cache: المتصفح يعيد التحقق بالبصمة في كل مرة (304 سريع)، فلا تظهر الصورة القديمة بعد تغييرها أو حذفها.
        http.Response.Headers.CacheControl = "private, no-cache";
        return Results.File(image.Bytes, image.ContentType);
    }

    private static async Task<IResult> SaveImageAsync(
        HttpContext http,
        Guid id,
        AuthService auth,
        ItemEditService edits,
        ItemImagePayload? payload,
        CancellationToken cancellationToken)
    {
        var access = await RequireCreateAsync(http, auth, [PermissionCodes.ItemsCreate, PermissionCodes.ItemsEditMaster], cancellationToken);
        if (access.Result is not null)
        {
            return access.Result;
        }

        return await ExecuteAsync(async () =>
        {
            await edits.SaveImageAsync(access.Caller!, id, payload ?? new ItemImagePayload("", "", "", 0, 0), cancellationToken);
            return Results.NoContent();
        });
    }

    private static async Task<IResult> DeleteImageAsync(
        HttpContext http,
        Guid id,
        AuthService auth,
        ItemEditService edits,
        CancellationToken cancellationToken)
    {
        var access = await RequireCreateAsync(http, auth, [PermissionCodes.ItemsCreate, PermissionCodes.ItemsEditMaster], cancellationToken);
        if (access.Result is not null)
        {
            return access.Result;
        }

        return await ExecuteAsync(async () =>
        {
            await edits.DeleteImageAsync(access.Caller!, id, cancellationToken);
            return Results.NoContent();
        });
    }

    private static async Task<IResult> PricesAsync(
        HttpContext http,
        Guid id,
        AuthService auth,
        ItemCatalogService catalog,
        CancellationToken cancellationToken)
    {
        var caller = await RequireViewAsync(http, auth, cancellationToken);
        if (caller.Result is not null)
        {
            return caller.Result;
        }

        var prices = await catalog.GetDefaultPriceViewsAsync(id, caller.Caller!.BranchId, cancellationToken);
        return prices is null ? Results.NotFound() : Results.Ok(prices);
    }

    private static async Task<IResult> UnitsAsync(
        HttpContext http,
        Guid id,
        AuthService auth,
        ItemCatalogService catalog,
        CancellationToken cancellationToken)
    {
        var caller = await RequireViewAsync(http, auth, cancellationToken);
        if (caller.Result is not null)
        {
            return caller.Result;
        }

        var units = await catalog.GetUnitViewsAsync(id, cancellationToken);
        return units is null ? Results.NotFound() : Results.Ok(units);
    }

    private static async Task<IResult> InventoryAsync(
        HttpContext http,
        Guid id,
        Guid? branchId,
        AuthService auth,
        ItemCatalogService catalog,
        ItemEditService edits,
        CancellationToken cancellationToken)
    {
        var caller = await RequireViewAsync(http, auth, cancellationToken);
        if (caller.Result is not null)
        {
            return caller.Result;
        }

        if (ItemStockRules.CentralStockBranch(caller.Caller!.BranchId, branchId, XtraPOS.Api.CentralHost.CentralFollowerRoute.Current is not null) is Guid other)
        {
            return await ExecuteAsync(async () =>
            {
                var remote = await edits.BranchStockAsync(id, other, cancellationToken);
                return remote is null ? Results.NotFound() : Results.Ok(remote);
            });
        }

        var inventory = await catalog.GetInventoryViewAsync(caller.Caller!.BranchId, id, cancellationToken);
        return inventory is null ? Results.NotFound() : Results.Ok(inventory);
    }

    private static async Task<IResult> MovementsAsync(
        HttpContext http,
        Guid id,
        Guid? branchId,
        AuthService auth,
        ItemCatalogService catalog,
        ItemEditService edits,
        CancellationToken cancellationToken)
    {
        var caller = await RequireViewAsync(http, auth, cancellationToken);
        if (caller.Result is not null)
        {
            return caller.Result;
        }

        if (ItemStockRules.CentralStockBranch(caller.Caller!.BranchId, branchId, XtraPOS.Api.CentralHost.CentralFollowerRoute.Current is not null) is Guid other)
        {
            return await ExecuteAsync(async () =>
            {
                var remote = await edits.BranchMovementsAsync(id, other, cancellationToken);
                return remote is null ? Results.NotFound() : Results.Ok(remote);
            });
        }

        var movements = await catalog.GetMovementViewsAsync(caller.Caller!.BranchId, id, cancellationToken);
        return movements is null ? Results.NotFound() : Results.Ok(movements);
    }

    /// <summary>«أرقام الطلب» للصنف: لكل من يستعرض الأصناف؛ مدة التوريد فقط قابلة للتعديل لمن يعدّل الأصناف.</summary>
    private static async Task<IResult> ReorderAsync(HttpContext http, Guid id, AuthService auth, ItemEditService edits, CancellationToken cancellationToken)
    {
        var caller = await RequireViewAsync(http, auth, cancellationToken);
        if (caller.Result is not null)
        {
            return caller.Result;
        }

        return await ExecuteAsync(async () =>
        {
            var view = await edits.ReorderAsync(id, cancellationToken);
            return view is null ? Results.NotFound() : Results.Ok(new { canEditLeadTime = caller.Caller!.CanEditMaster, figures = view });
        });
    }

    private static async Task<IResult> SaveLeadTimeAsync(
        HttpContext http,
        Guid id,
        AuthService auth,
        ItemEditService edits,
        XtraPOS.Api.Inventory.ItemLeadTimeRequest? request,
        CancellationToken cancellationToken)
    {
        var caller = await RequireViewAsync(http, auth, cancellationToken);
        if (caller.Result is not null)
        {
            return caller.Result;
        }

        var user = await auth.GetCurrentAsync(http, cancellationToken);
        if (user is null || request is null)
        {
            return request is null ? Results.BadRequest(new { message = "أدخل مدة التوريد." }) : Results.Unauthorized();
        }

        var name = string.IsNullOrWhiteSpace(user.FullName) ? user.DisplayName : user.FullName;
        return await ExecuteAsync(async () =>
        {
            await edits.SaveLeadTimeAsync(caller.Caller!, name, id, request.Days, cancellationToken);
            var view = await edits.ReorderAsync(id, cancellationToken);
            return view is null ? Results.NotFound() : Results.Ok(new { canEditLeadTime = caller.Caller!.CanEditMaster, figures = view });
        });
    }

    private static async Task<IResult> EditFormAsync(
        HttpContext http,
        Guid id,
        AuthService auth,
        ItemEditService edits,
        CancellationToken cancellationToken)
    {
        var caller = await RequireViewAsync(http, auth, cancellationToken);
        if (caller.Result is not null)
        {
            return caller.Result;
        }

        var form = await edits.GetEditFormAsync(caller.Caller!, id, cancellationToken);
        return form is null ? Results.NotFound() : Results.Ok(form);
    }

    private static async Task<IResult> UpdateMasterAsync(
        HttpContext http,
        Guid id,
        UpdateItemMasterRequest? request,
        AuthService auth,
        ItemEditService edits,
        CancellationToken cancellationToken)
    {
        var caller = await RequireViewAsync(http, auth, cancellationToken);
        if (caller.Result is not null)
        {
            return caller.Result;
        }

        return await ExecuteAsync(() => edits.UpdateMasterAsync(caller.Caller!, id, request ?? new UpdateItemMasterRequest(), cancellationToken));
    }

    private static async Task<IResult> UpdateUnitsAsync(
        HttpContext http,
        Guid id,
        UpdateItemUnitsRequest? request,
        AuthService auth,
        ItemEditService edits,
        CancellationToken cancellationToken)
    {
        var caller = await RequireViewAsync(http, auth, cancellationToken);
        if (caller.Result is not null)
        {
            return caller.Result;
        }

        return await ExecuteAsync(() => edits.UpdateUnitsAsync(caller.Caller!, id, request ?? new UpdateItemUnitsRequest(), cancellationToken));
    }

    private static async Task<IResult> UpdateDefaultPriceAsync(
        HttpContext http,
        Guid id,
        UpdateDefaultPriceRequest? request,
        AuthService auth,
        ItemEditService edits,
        CancellationToken cancellationToken)
    {
        var caller = await RequireViewAsync(http, auth, cancellationToken);
        if (caller.Result is not null)
        {
            return caller.Result;
        }

        return await ExecuteAsync(() => edits.UpdateDefaultPriceAsync(caller.Caller!, id, request ?? new UpdateDefaultPriceRequest(), cancellationToken));
    }

    private static async Task<IResult> UpdateBranchPriceAsync(
        HttpContext http,
        Guid id,
        UpdateBranchPriceRequest? request,
        AuthService auth,
        ItemEditService edits,
        CancellationToken cancellationToken)
    {
        var caller = await RequireViewAsync(http, auth, cancellationToken);
        if (caller.Result is not null)
        {
            return caller.Result;
        }

        return await ExecuteAsync(async () =>
        {
            await edits.UpdateBranchPriceAsync(caller.Caller!, id, request ?? new UpdateBranchPriceRequest(), cancellationToken);
            return Results.Ok(new { saved = true });
        });
    }

    private static async Task<IResult> UpdateBranchStateAsync(
        HttpContext http,
        Guid id,
        UpdateBranchStateRequest? request,
        AuthService auth,
        ItemEditService edits,
        CancellationToken cancellationToken)
    {
        var caller = await RequireViewAsync(http, auth, cancellationToken);
        if (caller.Result is not null)
        {
            return caller.Result;
        }

        return await ExecuteAsync(async () =>
        {
            await edits.UpdateBranchStateAsync(caller.Caller!, id, request ?? new UpdateBranchStateRequest(), cancellationToken);
            return Results.Ok(new { saved = true });
        });
    }

    private static async Task<IResult> ExecuteAsync(Func<Task<ItemWriteResponse>> action)
    {
        try
        {
            return Results.Ok(await action());
        }
        catch (ItemEditException exception)
        {
            return Results.Json(new { message = exception.Message }, statusCode: exception.StatusCode);
        }
    }

    private static async Task<IResult> ExecuteAsync(Func<Task<IResult>> action)
    {
        try
        {
            return await action();
        }
        catch (ItemEditException exception)
        {
            return Results.Json(new { message = exception.Message }, statusCode: exception.StatusCode);
        }
    }

    private static async Task<(IResult? Result, CatalogCaller? Caller)> RequireViewAsync(
        HttpContext http,
        AuthService auth,
        CancellationToken cancellationToken)
    {
        var caller = await auth.GetCatalogCallerAsync(http, cancellationToken);
        if (caller is null)
        {
            return (Results.Unauthorized(), null);
        }

        if (!caller.CanViewItems)
        {
            return (Results.Forbid(), null);
        }

        return (null, caller);
    }

    private static ItemActivityFilter ParseActivity(string? value) => value?.Trim().ToLowerInvariant() switch
    {
        "false" or "0" or "inactive" => ItemActivityFilter.Inactive,
        "all" => ItemActivityFilter.All,
        _ => ItemActivityFilter.Active,
    };

    private sealed class WarehouseCostRequest
    {
        public Guid ItemId { get; set; }
        public decimal UnitCost { get; set; }
    }

    private sealed class WarehouseReceiptRequest
    {
        public Guid ItemId { get; set; }
        public decimal Quantity { get; set; }
        public decimal UnitCost { get; set; }
    }

    private static ItemSort ParseSort(string? value) =>
        string.Equals(value?.Trim(), "name", StringComparison.OrdinalIgnoreCase)
            ? ItemSort.Name
            : ItemSort.Number;
}
