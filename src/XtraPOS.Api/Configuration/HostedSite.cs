namespace XtraPOS.Api.Configuration;

/// <summary>
/// المواقع العامة لـ XtraPOS (30 نوفمبر 2026):
/// - موقع التجربة test-pos.sharbelfashion.com: البيئة Staging، على قواعد التجربة، ومعه حماياته.
/// - الموقع الحقيقي app.vellpos.com: البيئة Public، على القواعد الحقيقية. يعمل كموقع التجربة تماماً
///   (معالج الإعداد للحاسوب، برنامج الفرع، الربط، العضوية)، بلا حمايات التجربة.
/// </summary>
public static class HostedSite
{
    public const string PublicEnvironment = "Public";
    public const string RealHost = HostedSiteOrigins.RealHost;
    public const string TestHost = HostedSiteOrigins.TestHost;
    public const string RealOrigin = HostedSiteOrigins.RealOrigin;
    public const string TestOrigin = HostedSiteOrigins.TestOrigin;

    public static IReadOnlyList<string> KnownHosts => HostedSiteOrigins.KnownHosts;

    /// <summary>موقع عام (التجربة أو الحقيقي): سلوك الموقع المستضاف خلف nginx.</summary>
    public static bool IsHostedSite(this IHostEnvironment environment) =>
        environment.IsStaging() || environment.IsEnvironment(PublicEnvironment);

    public static bool IsPublicSite(this IHostEnvironment environment) =>
        environment.IsEnvironment(PublicEnvironment);

    public static bool IsKnownHost(string? host) => HostedSiteOrigins.IsKnownHost(host);

    public static string? KnownOrigin(string? url) => HostedSiteOrigins.KnownOrigin(url);

    public static string? OriginFromZoneIdentifier(string? content) => HostedSiteOrigins.OriginFromZoneIdentifier(content);
}
