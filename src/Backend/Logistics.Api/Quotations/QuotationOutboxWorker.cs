using Logistics.Infrastructure.Quotations;
using Logistics.Application.Quotations;
using Microsoft.Extensions.Options;

namespace Logistics.Api.Quotations;

public sealed class QuotationOutboxWorker(IServiceScopeFactory scopes, IOptions<QuotationDeliveryOptions> options,
    ILogger<QuotationOutboxWorker> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        // No query, key generation or SMTP without explicit operator setup.
        if (!options.Value.Enabled) return;
        var configurationUnavailable = false;
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                using var scope = scopes.CreateScope();
                var processed = await scope.ServiceProvider.GetRequiredService<QuotationOutboxProcessor>().ProcessNextAsync(stoppingToken);
                if (configurationUnavailable)
                    logger.LogInformation("Quotation delivery configuration is available again.");
                configurationUnavailable = false;
                if (processed) continue;
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { return; }
            catch (QuotationDeliveryUnavailableException)
            {
                if (!configurationUnavailable)
                    logger.LogWarning("Quotation delivery configuration is unavailable; no jobs are claimed. Check options, keyring and SMTP configuration, then restart after changing settings.");
                configurationUnavailable = true;
            }
            catch (Exception e) when (e is not OutOfMemoryException and not StackOverflowException)
            {
                // Never log payload/token/connection strings or raw provider exception.
                logger.LogWarning("Quotation delivery worker unavailable ({ErrorType}); pending/unknown state is retained.", e.GetType().Name);
            }
            // Bound the wait even if the polling configuration itself is invalid.
            await Task.Delay(TimeSpan.FromSeconds(Math.Clamp(options.Value.PollSeconds, 1, 60)), stoppingToken);
        }
    }
}
