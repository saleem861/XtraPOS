using Microsoft.Data.SqlClient;
using XtraPOS.Api.Configuration;
using XtraPOS.Api.Data;

namespace XtraPOS.Api.Sync;

/// <summary>
/// حالة الوصول إلى المركز على جهاز الفرع (قرار المالك 18 ديسمبر 2026: الفرع المستقل لا يعتمد على الشبكة).
/// بلا إنترنت كانت كل شاشة تنتظر مهلة الاتصال بالمركز (5–8 ثوانٍ لكل محاولة) أو مهلة الأمر (30 ثانية)
/// على اتصال قديم في المجمع، فتتجمد شاشات مثل الجرار نصف دقيقة. الآن يفحص <see cref="CentralReachabilityMonitor"/>
/// المركز في الخلفية؛ فإذا انقطع: تُفرغ مجمعات الاتصال القديمة، وتصبح مهلة أي اتصال جديد بالمركز ثانية واحدة،
/// فتفشل المحاولة فوراً وتعمل الشاشة من بيانات الفرع المحلية كما هي مصممة.
/// </summary>
public static class CentralReachability
{
    public const int OfflineConnectTimeoutSeconds = 1;

    private const int Unknown = 0;
    private const int Online = 1;
    private const int Offline = 2;

    private static int state = Unknown;
    private static long offlineSinceTicks;

    /// <summary>آخر فحص للمركز فشل: لا تنتظر المركز.</summary>
    public static bool IsOffline => Volatile.Read(ref state) == Offline;

    public static DateTimeOffset? OfflineSince
    {
        get
        {
            var ticks = Interlocked.Read(ref offlineSinceTicks);
            return IsOffline && ticks > 0 ? new DateTimeOffset(ticks, TimeSpan.Zero) : null;
        }
    }

    /// <summary>مهلة الاتصال بالمركز: العادية ما دام متاحاً، وثانية واحدة إذا عُرف أنه منقطع.</summary>
    public static int ConnectTimeout(int normalSeconds)
        => IsOffline ? Math.Min(normalSeconds, OfflineConnectTimeoutSeconds) : normalSeconds;

    public static void MarkOnline()
    {
        Volatile.Write(ref state, Online);
        Interlocked.Exchange(ref offlineSinceTicks, 0);
    }

    public static void MarkOffline()
    {
        if (Interlocked.Exchange(ref state, Offline) == Offline)
        {
            return;
        }

        Interlocked.Exchange(ref offlineSinceTicks, DateTimeOffset.UtcNow.UtcTicks);
        // الاتصالات القديمة في المجمع تبدو مفتوحة بعد انقطاع الشبكة، وأول أمر عليها ينتظر 30 ثانية.
        SqlConnection.ClearAllPools();
    }

    /// <summary>للاختبارات فقط.</summary>
    public static void ResetForTests()
    {
        Volatile.Write(ref state, Unknown);
        Interlocked.Exchange(ref offlineSinceTicks, 0);
    }
}

/// <summary>يفحص المركز كل بضع ثوانٍ باستعلام صغير بمهلة قصيرة، على أجهزة الفروع فقط.</summary>
public sealed class CentralReachabilityMonitor(
    IServiceScopeFactory scopes,
    IHostEnvironment environment,
    ILogger<CentralReachabilityMonitor> logger) : BackgroundService
{
    internal static readonly TimeSpan OnlineInterval = TimeSpan.FromSeconds(10);
    internal static readonly TimeSpan OfflineInterval = TimeSpan.FromSeconds(5);
    internal const int ProbeTimeoutSeconds = 4;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (environment.IsHostedSite())
        {
            return;
        }

        await Task.Delay(TimeSpan.FromSeconds(2), stoppingToken);
        while (!stoppingToken.IsCancellationRequested)
        {
            var delay = OnlineInterval;
            try
            {
                delay = await ProbeAsync(stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception exception)
            {
                logger.LogDebug(exception, "Central reachability probe skipped.");
            }

            await Task.Delay(delay, stoppingToken);
        }
    }

    private async Task<TimeSpan> ProbeAsync(CancellationToken cancellationToken)
    {
        SqlEndpointSettings? settings;
        using (var scope = scopes.CreateScope())
        {
            var factory = scope.ServiceProvider.GetRequiredService<SqlConnectionFactory>();
            if (factory.TryCreateBranchConnectionString() is null)
            {
                return TimeSpan.FromMinutes(1);
            }

            settings = await scope.ServiceProvider.GetRequiredService<SyncEndpointStore>()
                .ReadSettingsAsync(DatabaseRole.Central, cancellationToken);
        }

        if (settings is null)
        {
            // فرع مستقل بلا مركز: لا شيء ينتظر الشبكة.
            CentralReachability.MarkOnline();
            return TimeSpan.FromMinutes(1);
        }

        var wasOffline = CentralReachability.IsOffline;
        if (await CanReachAsync(settings, cancellationToken))
        {
            if (wasOffline)
            {
                logger.LogInformation("Central is reachable again.");
            }

            CentralReachability.MarkOnline();
            return OnlineInterval;
        }

        if (!wasOffline)
        {
            logger.LogWarning("Central is not reachable; branch screens use local data until it returns.");
        }

        CentralReachability.MarkOffline();
        return OfflineInterval;
    }

    internal static async Task<bool> CanReachAsync(SqlEndpointSettings settings, CancellationToken cancellationToken)
    {
        var builder = new SqlConnectionStringBuilder(settings.BuildConnectionString(settings.DatabaseName))
        {
            ConnectTimeout = ProbeTimeoutSeconds,
            ApplicationName = "XtraPOS.Reachability",
        };
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(ProbeTimeoutSeconds + 2));
        try
        {
            await using var connection = new SqlConnection(builder.ConnectionString);
            await connection.OpenAsync(timeout.Token);
            await using var command = new SqlCommand("SELECT 1;", connection) { CommandTimeout = ProbeTimeoutSeconds };
            await command.ExecuteScalarAsync(timeout.Token);
            return true;
        }
        catch (Exception exception) when (exception is SqlException or InvalidOperationException or TimeoutException
            || (exception is OperationCanceledException && !cancellationToken.IsCancellationRequested))
        {
            // الاتصال المعطوب في المجمع لا يعود إليه فحص لاحق.
            SqlConnection.ClearPool(new SqlConnection(builder.ConnectionString));
            return false;
        }
    }
}

/// <summary>جواب موحد لأمر احتاج المركز والشبكة مقطوعة (يستعمله وسيط الأخطاء على جهاز الفرع).</summary>
public static class CentralOfflineAnswer
{
    public const string Code = "CENTRAL_OFFLINE";
    public const string Message = "لا يوجد اتصال بالإدارة المركزية الآن، وهذا الأمر يحتاج المركز. البيع وباقي العمل على هذا الجهاز مستمر، حاول هذا الأمر عند عودة الإنترنت.";

    // أرقام أخطاء الشبكة والمهلة في SqlClient (لا تشمل أخطاء البيانات مثل المفاتيح والقيود).
    private static readonly HashSet<int> NetworkNumbers = [-2, -1, 2, 5, 26, 40, 53, 64, 121, 233, 258, 10053, 10054, 10060, 10061, 10065, 11001, 11004, 40615];

    public static bool Matches(Exception exception)
    {
        for (var current = exception; current is not null; current = current.InnerException)
        {
            if (current is SqlException sql)
            {
                return NetworkNumbers.Contains(sql.Number) || (CentralReachability.IsOffline && sql.Number == 0);
            }
        }

        // اتصال معطوب بعد انقطاع الشبكة (يُرمى من SqlClient كـ InvalidOperationException).
        return CentralReachability.IsOffline
            && exception is InvalidOperationException invalid
            && invalid.Source == "Core Microsoft SqlClient Data Provider";
    }
}
