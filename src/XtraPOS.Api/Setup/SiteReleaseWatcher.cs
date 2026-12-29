using XtraPOS.Api.Platform;

namespace XtraPOS.Api.Setup;

/// <summary>
/// حاسوب الفرع: اتصال واحد مفتوح بالموقع لكل الجهاز. كل اتصال جديد (بعد نشر إصدار أو انقطاع الشبكة) يوقظ برنامج
/// التحديث ليفحص مرة واحدة. شاشة البيع لا تشارك في ذلك. وإن تعذر الاتصال يبقى فحص برنامج التحديث كل نصف ساعة.
/// </summary>
public sealed class SiteReleaseWatcher(IHttpClientFactory clients, ILogger<SiteReleaseWatcher> logger) : BackgroundService
{
    public const string LiveUrl = "https://app.vellpos.com/api/local-update/live";
    public static readonly TimeSpan FirstRetry = TimeSpan.FromSeconds(10);
    public static readonly TimeSpan LastRetry = TimeSpan.FromMinutes(5);
    /// <summary>الموقع يرسل نبضة كل 25 ثانية؛ صمت أطول يعني خطاً ميتاً.</summary>
    private static readonly TimeSpan Silence = TimeSpan.FromSeconds(80);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var retry = FirstRetry;
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                using var client = clients.CreateClient(LocalLicenseService.HttpClientName);
                client.Timeout = Timeout.InfiniteTimeSpan;
                await ListenAsync(client, LiveUrl, () =>
                {
                    retry = FirstRetry;
                    UpdaterChannel.Wake(UpdaterChannel.DefaultFolder);
                }, stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception exception)
            {
                logger.LogDebug(exception, "The release connection to the site ended.");
            }

            try
            {
                await Task.Delay(retry, stoppingToken);
            }
            catch (OperationCanceledException)
            {
                return;
            }

            retry = retry * 2 < LastRetry ? retry * 2 : LastRetry;
        }
    }

    public static async Task ListenAsync(HttpClient client, string url, Action connected, CancellationToken cancellationToken)
    {
        using var silence = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        silence.CancelAfter(Silence);
        using var response = await client.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, silence.Token);
        response.EnsureSuccessStatusCode();
        using var reader = new StreamReader(await response.Content.ReadAsStreamAsync(silence.Token));
        while (await reader.ReadLineAsync(silence.Token) is { } line)
        {
            silence.CancelAfter(Silence);
            if (line == "event: hello") connected();
        }
    }
}
