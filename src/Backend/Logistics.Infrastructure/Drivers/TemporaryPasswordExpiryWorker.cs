using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Logistics.Infrastructure.Drivers;

internal sealed class TemporaryPasswordExpiryWorker(
    IServiceScopeFactory scopeFactory,
    ILogger<TemporaryPasswordExpiryWorker> logger) : BackgroundService
{
    internal const int MaxBatchesPerCycle = 20;

    internal async Task<int> RunCycleAsync(CancellationToken stoppingToken)
    {
        var totalLocked = 0;
        for (var i = 0; i < MaxBatchesPerCycle && !stoppingToken.IsCancellationRequested; i++)
        {
            await using var scope = scopeFactory.CreateAsyncScope();
            var expiryService = scope.ServiceProvider.GetRequiredService<TemporaryPasswordExpiryService>();
            var lockedCount = await expiryService.LockExpiredAccountsAsync(stoppingToken);
            totalLocked += lockedCount;
            if (lockedCount < TemporaryPasswordExpiryService.DefaultBatchSize)
            {
                break;
            }
        }

        if (totalLocked > 0)
        {
            logger.LogInformation("Locked {Count} account(s) whose temporary password expired.", totalLocked);
        }

        return totalLocked;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromMinutes(1));
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await RunCycleAsync(stoppingToken);
                await timer.WaitForNextTickAsync(stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception exception)
            {
                logger.LogError(exception, "Failed to lock accounts with expired temporary passwords.");
                try
                {
                    await Task.Delay(TimeSpan.FromSeconds(30), stoppingToken);
                }
                catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
                {
                    break;
                }
            }
        }
    }
}
