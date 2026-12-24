using System.Globalization;
using System.Text.Json;
using Microsoft.Extensions.Options;
using XtraPOS.Api.Platform;

namespace XtraPOS.Api.Subscriptions;

/// <summary>منفّذ المهام: إصدار التراخيص، فحص الدفعات، الإشعارات. يُستعمل من العامل الخلفي ومن الاختبارات.</summary>
public sealed class PortalJobRunner(PlatformJobs jobs, PortalLicenseService licenses, PortalPaymentService payments, PortalNotifier notifier, ILogger<PortalJobRunner> logger)
{
    public Task<int> RunAsync(CancellationToken cancellationToken, string? jobKey = null) => jobs.RunDueAsync(ExecuteAsync, logger, cancellationToken, jobKey);

    private async Task ExecuteAsync(PlatformJob job, CancellationToken cancellationToken)
    {
        switch (job.Kind)
        {
            case PlatformJobs.Fulfill: await licenses.FulfillAsync(Guid.Parse(Value(job, "orderId")), cancellationToken); break;
            case PlatformJobs.PaymentCheck: await payments.ProcessAsync(Value(job, "reference"), cancellationToken); break;
            case PlatformJobs.RefundCheck: await payments.CheckRefundAsync(Value(job, "reference"), cancellationToken); break;
            case PlatformJobs.Notify: await notifier.SendAsync(job.Payload, cancellationToken); break;
            case PlatformJobs.AdminMail: await notifier.SendAdminAsync(job.Payload, cancellationToken); break;
            default: throw new JobSkippedException("unknown kind");
        }
    }

    private static string Value(PlatformJob job, string name)
    {
        using var document = JsonDocument.Parse(job.Payload);
        return document.RootElement.GetProperty(name).GetString()!;
    }
}

/// <summary>العامل الخلفي للبوابة على الموقع: لا يعمل إلا إن فُعّلت البوابة وأُعدّت قاعدة المنصّة.</summary>
public sealed class SubscriptionWorker(IServiceScopeFactory scopes, PlatformDatabase platform, PlatformJobs jobs, IOptions<SubscriptionOptions> options, ILogger<SubscriptionWorker> logger)
    : BackgroundService
{
    private static readonly TimeSpan Every = TimeSpan.FromSeconds(15);
    private const int ParallelRunners = 3;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!options.Value.Enabled || !platform.IsConfigured) return;
        await Task.WhenAll(Enumerable.Range(0, ParallelRunners).Select(_ => JobsAsync(stoppingToken)).Append(ScheduleAsync(stoppingToken)));
    }

    private async Task JobsAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            await GuardAsync("jobs", services => services.GetRequiredService<PortalJobRunner>().RunAsync(stoppingToken), stoppingToken);
            await QuietAsync(() => jobs.WaitAsync(Every, stoppingToken));
        }
    }

    private async Task ScheduleAsync(CancellationToken stoppingToken)
    {
        var expiryScan = DateTime.MinValue;
        while (!stoppingToken.IsCancellationRequested)
        {
            await GuardAsync("payments", services => services.GetRequiredService<PortalPaymentService>().CheckDueAsync(stoppingToken), stoppingToken);
            if (DateTime.UtcNow - expiryScan > TimeSpan.FromHours(1))
            {
                expiryScan = DateTime.UtcNow;
                await GuardAsync("expiry", services => services.GetRequiredService<PortalNotifier>().ScanExpiringAsync(stoppingToken), stoppingToken);
                await GuardAsync("daily", services => DailyAsync(services, stoppingToken), stoppingToken);
            }

            await QuietAsync(() => Task.Delay(TimeSpan.FromSeconds(30), stoppingToken));
        }
    }

    /// <summary>مرة كل يوم: مطابقة كشف المزود لآخر أسبوع، وتنظيف ما لا حاجة إليه. يُسجل اليوم بعد النجاح فقط.</summary>
    private async Task DailyAsync(IServiceProvider services, CancellationToken cancellationToken)
    {
        var today = DateTime.UtcNow.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        await using var connection = await platform.OpenAsync(cancellationToken);
        if (await PortalSql.ScalarAsync<string>(connection, null, "SELECT SettingValue FROM dbo.PlatformSettings WHERE SettingKey = N'LastReconciledOn';", cancellationToken) == today) return;
        if (services.GetRequiredService<IPaymentProvider>().IsConfigured)
        {
            await services.GetRequiredService<PortalPaymentService>().ReconcileAsync(DateTime.UtcNow.AddDays(-7), cancellationToken);
        }

        await PortalSql.ExecuteAsync(connection, null,
            """
            DELETE FROM dbo.PortalSessions WHERE ExpiresAt < SYSUTCDATETIME();
            DELETE FROM dbo.PortalOtpChallenges WHERE CreatedAt < DATEADD(DAY, -30, SYSUTCDATETIME());
            DELETE FROM dbo.PlatformJobs WHERE Status IN (N'Done', N'Skipped') AND CompletedAt < DATEADD(DAY, -180, SYSUTCDATETIME());
            UPDATE dbo.PlatformSettings SET SettingValue = @today WHERE SettingKey = N'LastReconciledOn';
            IF @@ROWCOUNT = 0 INSERT INTO dbo.PlatformSettings (SettingKey, SettingValue) VALUES (N'LastReconciledOn', @today);
            """,
            cancellationToken, ("today", today));
    }

    private async Task GuardAsync(string name, Func<IServiceProvider, Task> action, CancellationToken stoppingToken)
    {
        try
        {
            await using var scope = scopes.CreateAsyncScope();
            await action(scope.ServiceProvider);
        }
        catch (Exception exception) when (!stoppingToken.IsCancellationRequested)
        {
            logger.LogWarning(exception, "Subscription worker step {Step} failed and will run again.", name);
        }
        catch (OperationCanceledException)
        {
            // إيقاف الخدمة.
        }
    }

    private static async Task QuietAsync(Func<Task> wait)
    {
        try
        {
            await wait();
        }
        catch (OperationCanceledException)
        {
            // إيقاف الخدمة.
        }
    }
}
