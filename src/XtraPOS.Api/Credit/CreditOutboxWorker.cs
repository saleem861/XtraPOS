using Microsoft.Data.SqlClient;
using XtraPOS.Api.Data;
using XtraPOS.Api.Operations;
using XtraPOS.Api.Sync;

namespace XtraPOS.Api.Credit;

public sealed class CreditOutboxWorker(
    IServiceScopeFactory scopes,
    ILogger<CreditOutboxWorker> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            var delay = TimeSpan.FromSeconds(30);
            try
            {
                delay = await ProcessAsync(stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception exception)
            {
                logger.LogWarning(exception, "Credit outbox recovery paused.");
                WriteDiagnostic(exception);
            }

            await Task.Delay(delay, stoppingToken);
        }
    }

    private void WriteDiagnostic(Exception exception)
    {
        try
        {
            using var scope = scopes.CreateScope();
            var environment = scope.ServiceProvider.GetRequiredService<IHostEnvironment>();
            XtraPOS.Api.Diagnostics.DiagnosticLog.Write(environment, "outbox-error", exception.GetType().Name + " " + exception.Message + " @ " + exception.TargetSite?.DeclaringType?.Name + "." + exception.TargetSite?.Name);
        }
        catch
        {
            // السجل التشخيصي لا يوقف العامل.
        }
    }

    private async Task<TimeSpan> ProcessAsync(CancellationToken cancellationToken)
    {
        using var scope = scopes.CreateScope();
        var branchFactory = scope.ServiceProvider.GetRequiredService<SqlConnectionFactory>();
        var branchConnection = branchFactory.TryCreateBranchConnectionString();
        if (branchConnection is null)
        {
            return TimeSpan.FromMinutes(1);
        }

        var centralSettings = await scope.ServiceProvider.GetRequiredService<SyncEndpointStore>()
            .ReadSettingsAsync(DatabaseRole.Central, cancellationToken);
        if (centralSettings is null)
        {
            return TimeSpan.FromMinutes(1);
        }

        await using var branch = new SqlConnection(branchConnection);
        var centralConnection = centralSettings.BuildConnectionString(centralSettings.DatabaseName);
        await using var central = new SqlConnection(centralConnection);
        await branch.OpenAsync(cancellationToken);
        await central.OpenAsync(cancellationToken);
        await EnsureCentralSchemaAsync(scope.ServiceProvider, centralConnection, cancellationToken);
        await EnsureCounterSaleNumbersAsync(branch, central, cancellationToken);
        await BranchOperationLog.PurgeAsync(branch, cancellationToken);
        var processor = scope.ServiceProvider.GetRequiredService<CreditOutboxProcessor>();
        var collection = scope.ServiceProvider.GetRequiredService<CreditCollectionService>();
        var reversal = scope.ServiceProvider.GetRequiredService<CreditReversalService>();
        try
        {
            // سجل «توجيه التحقق» يُرحَّل وحده، بلا طابور العمليات.
            await XtraPOS.Api.Membership.MembershipRoutingEventLog.RelayPendingAsync(central, branch, cancellationToken);
        }
        catch (SqlException exception)
        {
            logger.LogInformation(exception, "Membership routing events were not relayed yet.");
        }

        var head = await BranchOperationLog.HeadTypeAsync(branch, cancellationToken);
        object? outcome = head switch
        {
            "CreditSale" => await processor.ProcessOnceAsync(central, branch, Environment.MachineName, cancellationToken),
            "DebtCollection" => await collection.RecoverOnceAsync(central, branch, Environment.MachineName, cancellationToken),
            "CollectionReversal" => await reversal.RecoverOnceAsync(central, branch, Environment.MachineName, cancellationToken),
            "CustomerUpsert" => await scope.ServiceProvider.GetRequiredService<BranchCardOutboxSync>().RelayCustomerAsync(central, branch, cancellationToken),
            "MembershipEnrollment" or "MembershipUpsert" => await MembershipReplica.RelayAsync(central, branch, cancellationToken),
            "CompletedSale" => await XtraPOS.Api.Sales.SaleCentralRelay.RelayAsync(central, branch, cancellationToken),
            "CashDrawerCount" or "CashDrawerDecision" => await scope.ServiceProvider.GetRequiredService<XtraPOS.Api.Sales.CashDrawerService>().RelayLoggedAsync(cancellationToken),
            "DeviceSettings" => await XtraPOS.Api.Devices.PosDeviceSettingsService.RelayLoggedAsync(central, branch, cancellationToken),
            "EmployeeCashErrorAction" => await XtraPOS.Api.Sales.EmployeeCashErrorService.RelayLoggedAsync(central, branch, cancellationToken),
            "CustomerStarThresholds" => await XtraPOS.Api.Customers.CustomerPurchasesService.RelayLoggedAsync(central, branch, cancellationToken),
            "MembershipRoutingRules" => await XtraPOS.Api.Membership.MembershipRoutingService.RelayLoggedAsync(central, branch, cancellationToken),
            "QuickItemSet" => await XtraPOS.Api.Catalog.QuickItemsService.RelayLoggedAsync(central, branch, cancellationToken),
            null => await processor.ProcessOnceAsync(central, branch, Environment.MachineName, cancellationToken)
                ?? (object?)await collection.RecoverOnceAsync(central, branch, Environment.MachineName, cancellationToken)
                ?? await reversal.RecoverOnceAsync(central, branch, Environment.MachineName, cancellationToken),
            _ => null,
        };
        if (outcome is null)
        {
            return TimeSpan.FromSeconds(30);
        }

        logger.LogInformation("Credit outbox recovery finished with {Outcome}.", outcome);
        return TimeSpan.FromSeconds(2);
    }

    private bool _counterSaleNumbers;

    /// <summary>كاونتر بقاعدة خاصة: مرة واحدة بعد كل تشغيل. الفشل لا يوقف الترحيل ويُعاد في الدورة التالية.</summary>
    private async Task EnsureCounterSaleNumbersAsync(SqlConnection branch, SqlConnection central, CancellationToken cancellationToken)
    {
        if (_counterSaleNumbers) return;
        try
        {
            await XtraPOS.Api.Sales.CounterSaleNumbers.PrepareIfCounterAsync(branch, cancellationToken);
            var moved = await XtraPOS.Api.Sales.CounterSaleNumbers.MoveAheadOfBranchAsync(branch, central, cancellationToken);
            _counterSaleNumbers = true;
            if (moved > 0) logger.LogInformation("{Moved} counter sales moved to the point's own number block.", moved);
        }
        catch (SqlException exception)
        {
            logger.LogWarning(exception, "Counter sale numbers were not moved yet.");
        }
    }

    private static int _centralSchema;
    private async Task EnsureCentralSchemaAsync(IServiceProvider services, string centralConnection, CancellationToken cancellationToken)
    {
        if (Interlocked.CompareExchange(ref _centralSchema, 1, 0) != 0)
        {
            return;
        }

        try
        {
            await services.GetRequiredService<XtraPOS.Api.Data.Central.CentralMigrationRunner>()
                .ApplyAsync(centralConnection, cancellationToken);
            logger.LogInformation("Pending central schema updates were applied.");
        }
        catch (Exception exception)
        {
            Interlocked.Exchange(ref _centralSchema, 0);
            logger.LogWarning(exception, "Pending central schema updates were not applied.");
        }
    }
}
