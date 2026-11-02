using Logistics.Application.Contracts;
using Logistics.Infrastructure.Contracts;
using Microsoft.Extensions.Options;

namespace Logistics.Api.Quotations;

public sealed class DepositExpiryWorker(IServiceScopeFactory scopes, IOptions<DepositExpiryOptions> options,
    ILogger<DepositExpiryWorker> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!options.Value.Enabled) return;
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await using var scope = scopes.CreateAsyncScope();
                var payments = scope.ServiceProvider.GetRequiredService<IDepositPaymentService>();
                await payments.ExpireDueAsync(stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { break; }
            catch (Exception e) when (e is not OutOfMemoryException)
            { logger.LogWarning("Deposit expiry cycle needs recovery ({ErrorType}).", e.GetType().Name); }
            try { await Task.Delay(TimeSpan.FromSeconds(options.Value.PollSeconds), stoppingToken); }
            catch (OperationCanceledException) { break; }
        }
    }
}
