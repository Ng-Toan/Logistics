using Logistics.Infrastructure.Quotations;
using Microsoft.Extensions.Options;

namespace Logistics.Api.Quotations;

public sealed class QuotationOutboxWorker(IServiceScopeFactory scopes, IOptions<QuotationDeliveryOptions> options,
    ILogger<QuotationOutboxWorker> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        // No query, key generation or SMTP without explicit operator setup.
        if (!options.Value.Enabled) return;
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                using var scope = scopes.CreateScope();
                if (await scope.ServiceProvider.GetRequiredService<QuotationOutboxProcessor>().ProcessNextAsync(stoppingToken)) continue;
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { return; }
            catch (Exception e) when (e is not OutOfMemoryException and not StackOverflowException)
            {
                // Never log payload/token/connection strings or raw provider exception.
                logger.LogWarning("Quotation delivery worker unavailable ({ErrorType}); pending/unknown state is retained.", e.GetType().Name);
            }
            await Task.Delay(TimeSpan.FromSeconds(Math.Max(1, options.Value.PollSeconds)), stoppingToken);
        }
    }
}
