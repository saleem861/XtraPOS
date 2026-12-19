using System.Security.Cryptography;
using System.Text;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;

namespace XtraPOS.Api.Setup;

/// <summary>
/// النقطة التابعة (موبايل أو حاسوب بلا برنامج فرع) تبيع من الموقع العام نفسه، فلا «برنامج فرع» ينشر رمز
/// نقطتها لصفحات العضوية. هنا يقوم الموقع بدور برنامج الفرع لنفسه: يستدعي مسارات /api/branch-agent/membership
/// على عنوانه المحلي بسرّ عشوائي يُولَّد عند كل تشغيل ولا يغادر هذه العملية.
/// </summary>
public sealed class SiteLoopback(IServiceProvider services)
{
    private readonly object _gate = new();
    private HttpClient? _client;

    public string Secret { get; } = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));

    public bool Accepts(string? bearer) =>
        bearer is { Length: > 0 }
        && CryptographicOperations.FixedTimeEquals(Encoding.ASCII.GetBytes(bearer), Encoding.ASCII.GetBytes(Secret));

    /// <summary>null قبل أن يبدأ الخادم بالاستماع، أو إن لم يكن له عنوان HTTP محلي.</summary>
    public HttpClient? Client()
    {
        if (_client is not null) return _client;
        var addresses = services.GetService<IServer>()?.Features.Get<IServerAddressesFeature>()?.Addresses;
        if (LocalAddress(addresses ?? []) is not { } address) return null;
        lock (_gate)
        {
            return _client ??= new HttpClient { BaseAddress = address, Timeout = TimeSpan.FromSeconds(10) };
        }
    }

    /// <summary>أول عنوان HTTP يستمع عليه الخادم، بصيغة تُطلب من الجهاز نفسه (127.0.0.1 بدل * و + و 0.0.0.0).</summary>
    public static Uri? LocalAddress(IEnumerable<string> addresses)
    {
        foreach (var raw in addresses)
        {
            var text = raw.Replace("://+", "://127.0.0.1", StringComparison.Ordinal).Replace("://*", "://127.0.0.1", StringComparison.Ordinal);
            if (!Uri.TryCreate(text, UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttp) continue;
            var host = uri.Host is "0.0.0.0" or "[::]" or "::" ? "127.0.0.1" : uri.Host;
            return new UriBuilder(Uri.UriSchemeHttp, host, uri.Port, "/").Uri;
        }

        return null;
    }
}
