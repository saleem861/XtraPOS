namespace XtraPOS.Api.Configuration;

/// <summary>
/// المواقع المعروفة بلا اعتماد على ASP.NET، فيُضمَّن هذا الملف أيضاً في مثبّت برنامج الفرع.
/// </summary>
public static class HostedSiteOrigins
{
    /// <summary>الموقع الحقيقي (3 ديسمبر 2026): app.vellpos.com.</summary>
    public const string RealHost = "app.vellpos.com";
    /// <summary>العنوان السابق للموقع الحقيقي. ما زال يعمل على الخادم نفسه حتى تتحدث كل الأجهزة، فيبقى مقبولاً.</summary>
    public const string LegacyRealHost = "app.xtrapos.uk";
    public const string TestHost = "test-pos.sharbelfashion.com";
    public const string RealOrigin = "https://" + RealHost;
    public const string LegacyRealOrigin = "https://" + LegacyRealHost;
    public const string TestOrigin = "https://" + TestHost;

    public static readonly IReadOnlyList<string> KnownHosts = new[] { RealHost, LegacyRealHost, TestHost };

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
