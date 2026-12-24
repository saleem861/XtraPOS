using System.Threading.RateLimiting;
using XtraPOS.Api.CentralHost;

namespace XtraPOS.Api.Subscriptions;

/// <summary>حماية مشتركة لمسارات البوابة وصفحة البائع: المصدر نفسه (CSRF)، حد الطلبات، والأخطاء بلغة العميل.</summary>
public static class PortalSecurity
{
    private static readonly PartitionedRateLimiter<string> Limiter = PartitionedRateLimiter.Create<string, string>(address =>
        RateLimitPartition.GetSlidingWindowLimiter(address, _ => new SlidingWindowRateLimiterOptions
        {
            PermitLimit = 240, Window = TimeSpan.FromMinutes(1), SegmentsPerWindow = 6, QueueLimit = 0,
        }));

    public static string? Address(HttpContext http) => http.Connection.RemoteIpAddress?.ToString();

    public static string Language(HttpContext http) => http.Request.Headers["X-Portal-Language"].ToString() == "en" ? "en" : "ar";

    /// <summary>
    /// الطلبات التي تغيّر شيئاً تُقبل من صفحات الموقع نفسه فقط. المتصفح يضع Sec-Fetch-Site أو Origin بنفسه ولا تستطيع
    /// صفحة أخرى تزويرهما؛ وغيابهما معاً رفض.
    /// </summary>
    public static bool IsSameOrigin(HttpRequest request)
    {
        if (HttpMethods.IsGet(request.Method) || HttpMethods.IsHead(request.Method) || HttpMethods.IsOptions(request.Method)) return true;
        var site = request.Headers["Sec-Fetch-Site"].ToString();
        if (site.Length > 0) return site == "same-origin";
        return string.Equals(request.Headers.Origin.ToString(), $"{request.Scheme}://{request.Host}", StringComparison.OrdinalIgnoreCase);
    }

    public static bool Allow(HttpContext http)
    {
        using var lease = Limiter.AttemptAcquire(Address(http) ?? "?");
        return lease.IsAcquired;
    }

    public static IResult Problem(PortalException exception, string language) =>
        Results.Json(new { code = exception.Code, message = PortalTexts.Of(exception.Code, language), data = exception.Payload }, statusCode: exception.Status);

    public static IReadOnlySet<string> Origins(HttpContext http) => CentralHostEndpoints.PasskeyOrigins(http);
    public static string RelyingParty(HttpContext http) => CentralHostEndpoints.RelyingParty(http);
}
