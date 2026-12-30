using System.Net;
using XtraPOS.Api.Devices;
using XtraPOS.Api.Security;

namespace XtraPOS.Api.Endpoints;

/// <summary>
/// طابعة جهاز الكاشير عبر برنامج الفرع (الطلب من المتصفح على الجهاز نفسه فقط).
/// GET  /api/local-printer/printers     الطابعات المعرّفة على الجهاز ومصادر الورق لكل منها
/// POST /api/local-printer/open-drawer  أمر طباعة فارغ على مصدر «No Cut No Feed» لفتح درج النقود
/// POST /api/local-printer/print-receipt طباعة الوصل مباشرة على مصدر «Cut/Feed» دون نافذة طباعة
/// POST /api/local-printer/print-labels طباعة ملصقات الباركود مباشرة بمقاسها الحقيقي
/// </summary>
public static class LocalPrinterEndpoints
{
    public static void MapLocalPrinterEndpoints(this WebApplication app)
    {
        var group = app.MapGroup("/api/local-printer");
        group.MapGet("/printers", PrintersAsync);
        group.MapPost("/open-drawer", OpenDrawerAsync);
        group.MapPost("/print-receipt", PrintReceiptAsync);
        group.MapPost("/print-labels", PrintLabelsAsync);
    }

    private static async Task<IResult> PrintersAsync(HttpContext http, AuthService auth, CancellationToken cancellationToken)
    {
        if (!IsLocal(http))
        {
            return Results.Ok(new LocalPrinterList(false, LocalPrinterService.NotSupportedMessage, []));
        }

        return await auth.GetPosDeviceContextAsync(http, cancellationToken) is null
            ? Results.Unauthorized()
            : Results.Ok(LocalPrinterService.List());
    }

    private static async Task<IResult> OpenDrawerAsync(
        HttpContext http,
        AuthService auth,
        OpenDrawerRequest? request,
        CancellationToken cancellationToken)
    {
        if (!IsLocal(http))
        {
            return Results.Ok(new OpenDrawerResult(false, LocalPrinterService.NotSupportedMessage, Unsupported: true));
        }

        if (await auth.GetPosDeviceContextAsync(http, cancellationToken) is null)
        {
            return Results.Unauthorized();
        }

        // الطباعة متزامنة في ويندوز؛ تُنفَّذ خارج خيط الطلب.
        var result = await Task.Run(() => LocalPrinterService.OpenDrawer(request ?? new OpenDrawerRequest(null, null)), cancellationToken);
        return Results.Ok(result);
    }

    private static async Task<IResult> PrintReceiptAsync(
        HttpContext http,
        AuthService auth,
        ReceiptPrintRequest request,
        CancellationToken cancellationToken)
    {
        if (!IsLocal(http))
        {
            return Results.Ok(new OpenDrawerResult(false, LocalPrinterService.NotSupportedMessage, Unsupported: true));
        }

        if (await auth.GetPosDeviceContextAsync(http, cancellationToken) is null)
        {
            return Results.Unauthorized();
        }

        var result = await Task.Run(() => LocalPrinterService.PrintReceipt(request), cancellationToken);
        return Results.Ok(result);
    }

    private static async Task<IResult> PrintLabelsAsync(
        HttpContext http,
        AuthService auth,
        LabelPrintRequest request,
        CancellationToken cancellationToken)
    {
        if (!IsLocal(http))
        {
            return Results.Ok(new OpenDrawerResult(false, LocalPrinterService.NotSupportedMessage, Unsupported: true));
        }

        if (await auth.GetPosDeviceContextAsync(http, cancellationToken) is null)
        {
            return Results.Unauthorized();
        }

        var result = await Task.Run(() => LabelPrinter.Print(request), CancellationToken.None);
        return Results.Ok(result);
    }

    /// <summary>الطلب من المتصفح على الجهاز نفسه الذي يعمل عليه برنامج الفرع.</summary>
    private static bool IsLocal(HttpContext http) =>
        http.Connection.RemoteIpAddress is { } remote && IPAddress.IsLoopback(remote);
}
