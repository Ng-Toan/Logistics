using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Logistics.Infrastructure.Drivers;

internal sealed class TemporaryPasswordExpiryWorker(
    IServiceScopeFactory scopeFactory,
    ILogger<TemporaryPasswordExpiryWorker> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromMinutes(1));
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await using var scope = scopeFactory.CreateAsyncScope();
                var expiryService = scope.ServiceProvider.GetRequiredService<TemporaryPasswordExpiryService>();
                var lockedCount = await expiryService.LockExpiredAccountsAsync(stoppingToken);
                if (lockedCount > 0)
                    logger.LogInformation("Locked {Count} account(s) whose temporary password expired.", lockedCount);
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
