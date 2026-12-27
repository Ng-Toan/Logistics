using Logistics.Application.Contracts;
using Logistics.Infrastructure.Contracts;
using Microsoft.Extensions.Options;

namespace Logistics.Api.Quotations;

public sealed class ContractEmailWorker(
    IServiceScopeFactory scopes,
    IOptions<ContractEmailOptions> options,
    ILogger<ContractEmailWorker> logger) : BackgroundService
{
    internal const int MaxJobsPerCycle = 50;

    internal async Task<int> DrainCycleAsync(CancellationToken stoppingToken)
    {
        var processedCount = 0;
        for (var i = 0; i < MaxJobsPerCycle && !stoppingToken.IsCancellationRequested; i++)
        {
            await using var scope = scopes.CreateAsyncScope();
            var processor = scope.ServiceProvider.GetRequiredService<ContractEmailProcessor>();
            var processed = await processor.RunOneAsync(stoppingToken);
            if (!processed)
            {
                break;
            }

            processedCount++;
        }

        return processedCount;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!options.Value.Enabled)
        {
            return;
        }

        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await DrainCycleAsync(stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception e) when (e is not OutOfMemoryException)
            {
                logger.LogWarning(
                    "Contract email cycle needs recovery ({ErrorType}); no raw payload/token logged.",
                    e.GetType().Name);
            }

            try
            {
                await Task.Delay(TimeSpan.FromSeconds(Math.Max(1, options.Value.PollSeconds)), stoppingToken);
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }
    }
}
