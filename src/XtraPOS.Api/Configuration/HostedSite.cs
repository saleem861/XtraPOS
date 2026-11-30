namespace XtraPOS.Api.Configuration;

/// <summary>
/// المواقع العامة لـ XtraPOS (30 نوفمبر 2026):
/// - موقع التجربة test-pos.sharbelfashion.com: البيئة Staging، على قواعد التجربة، ومعه حماياته.
/// - الموقع الحقيقي app.xtrapos.uk: البيئة Public، على القواعد الحقيقية. يعمل كموقع التجربة تماماً
///   (معالج الإعداد للحاسوب، برنامج الفرع، الربط، العضوية)، بلا حمايات التجربة.
/// </summary>
public static class HostedSite
{
    public const string PublicEnvironment = "Public";
    public const string RealHost = "app.xtrapos.uk";
    public const string TestHost = "test-pos.sharbelfashion.com";
    public const string RealOrigin = "https://" + RealHost;
    public const string TestOrigin = "https://" + TestHost;

    public static readonly IReadOnlyList<string> KnownHosts = [RealHost, TestHost];

    /// <summary>موقع عام (التجربة أو الحقيقي): سلوك الموقع المستضاف خلف nginx.</summary>
    public static bool IsHostedSite(this IHostEnvironment environment) =>
        environment.IsStaging() || environment.IsEnvironment(PublicEnvironment);

    public static bool IsPublicSite(this IHostEnvironment environment) =>
        environment.IsEnvironment(PublicEnvironment);

    public static bool IsKnownHost(string? host) =>
        !string.IsNullOrWhiteSpace(host) && KnownHosts.Contains(host.Trim(), StringComparer.OrdinalIgnoreCase);

    /// <summary>https://host لأحد المواقع المعروفة، أو null.</summary>
    public static string? KnownOrigin(string? url)
    {
        if (!Uri.TryCreate(url?.Trim(), UriKind.Absolute, out var uri)) return null;
        if (uri.Scheme != Uri.UriSchemeHttps || !IsKnownHost(uri.Host) || !uri.IsDefaultPort) return null;
        return "https://" + uri.Host.ToLowerInvariant();
    }

    /// <summary>
    /// ويندوز يكتب مع كل ملف محمَّل من المتصفح بيانات Zone.Identifier (HostUrl و ReferrerUrl).
    /// منها يعرف مثبّت برنامج الفرع الموقع الذي نُزّل منه، فيرتبط به. غير ذلك: null.
    /// </summary>
    public static string? OriginFromZoneIdentifier(string? content)
    {
        if (string.IsNullOrWhiteSpace(content)) return null;
        string? referrer = null;
        foreach (var raw in content.Split('\n'))
        {
            var line = raw.Trim();
            if (line.StartsWith("HostUrl=", StringComparison.OrdinalIgnoreCase))
            {
                var host = KnownOrigin(line["HostUrl=".Length..]);
                if (host is not null) return host;
            }
            else if (line.StartsWith("ReferrerUrl=", StringComparison.OrdinalIgnoreCase))
            {
                referrer ??= KnownOrigin(line["ReferrerUrl=".Length..]);
            }
        }

        return referrer;
    }
}
