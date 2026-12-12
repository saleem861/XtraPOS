using Microsoft.Data.SqlClient;
using XtraPOS.Api.Data;

namespace XtraPOS.Api.Sales;

/// <summary>
/// يرسل عمليات تحويل المال إلى المركز ويسحب الوارد لكل قاعدة فرع على هذا الجهاز، كل بضع ثوانٍ.
/// مستقل عن رأس طابور سجل العمليات: تحويل عالق لا يوقف المبيعات، وبيعة عالقة لا تؤخر استلام المال.
/// </summary>
public sealed class CashTransferRelayWorker(IServiceProvider services, ILogger<CashTransferRelayWorker> logger) : BackgroundService
{
    private static readonly TimeSpan Idle = TimeSpan.FromSeconds(15);
    private static readonly TimeSpan AfterFailure = TimeSpan.FromSeconds(45);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            await Task.Delay(TimeSpan.FromSeconds(10), stoppingToken);
        }
        catch (OperationCanceledException)
        {
            return;
        }

        while (!stoppingToken.IsCancellationRequested)
        {
            var delay = Idle;
            try
            {
                if (!await RunOnceAsync(stoppingToken)) delay = AfterFailure;
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception exception)
            {
                logger.LogWarning(exception, "Cash transfers were not relayed; they stay in the log and retry.");
                delay = AfterFailure;
            }

            try
            {
                await Task.Delay(delay, stoppingToken);
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }
    }

    private async Task<bool> RunOnceAsync(CancellationToken cancellationToken)
    {
        using var scope = services.CreateScope();
        var directory = scope.ServiceProvider.GetRequiredService<DeviceDatabaseDirectory>();
        var databases = new List<string?> { null };
        databases.AddRange(directory.Databases());
        var healthy = true;
        foreach (var database in databases.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            BranchDatabaseOverride.Set(database);
            try
            {
                var branchConnection = scope.ServiceProvider.GetRequiredService<SqlConnectionFactory>().TryCreateBranchConnectionString();
                if (branchConnection is null) continue;
                await using var local = new SqlConnection(branchConnection);
                await local.OpenAsync(cancellationToken);
                if (!await CashTransferService.LocalReadyAsync(local, cancellationToken)) continue;

                await using var central = await scope.ServiceProvider.GetRequiredService<CashTransferService>().OpenCentralAsync(cancellationToken);
                if (central is null)
                {
                    healthy = false;
                    continue;
                }

                foreach (var point in await CashTransferService.LocalPointsAsync(local, cancellationToken))
                {
                    await CashTransferService.PublishPointAsync(local, central, point.BranchId, point.StationId, point.DeviceId, null, cancellationToken);
                }

                var sent = await CashTransferService.RelayAsync(local, central, cancellationToken);
                var pulled = 0;
                foreach (var branchId in await CashTransferService.LocalBranchesAsync(local, cancellationToken))
                {
                    pulled += await CashTransferService.PullAsync(local, central, branchId, cancellationToken);
                }

                if (sent + pulled > 0)
                {
                    logger.LogInformation("Cash transfers: relayed {Sent}, pulled {Pulled}.", sent, pulled);
                }
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                healthy = false;
                logger.LogWarning(exception, "Cash transfers were not relayed; they stay in the log and retry.");
            }
            finally
            {
                BranchDatabaseOverride.Set(null);
            }
        }

        return healthy;
    }
}
