using Logistics.Application.Realtime;
using Logistics.Contracts.Realtime;
using Logistics.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace Logistics.Api.Realtime;

// At-least-once delivery: the PostgreSQL row survives process restarts. The GPS ID lets
// clients suppress a repeated send if the process crashes after send but before marking it.
internal sealed class GpsRealtimeOutboxWorker(
    IServiceScopeFactory scopes,
    TimeProvider clock,
    ILogger<GpsRealtimeOutboxWorker> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                var processed = await ProcessOneAsync(stoppingToken);
                if (!processed) await Task.Delay(TimeSpan.FromSeconds(2), stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { break; }
            catch (Exception error)
            {
                logger.LogError(error, "GPS realtime outbox scan failed; retrying");
                await Task.Delay(TimeSpan.FromSeconds(5), stoppingToken);
            }
        }
    }

    internal async Task<bool> ProcessOneAsync(CancellationToken cancellationToken)
    {
        await using var scope = scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<LogisticsDbContext>();
        var publisher = scope.ServiceProvider.GetRequiredService<IRealtimeEventPublisher>();
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        var now = clock.GetUtcNow();
        var pending = await db.GpsRealtimeOutbox.FromSqlInterpolated($"""
            SELECT * FROM public.gps_realtime_outbox
            WHERE published_at IS NULL AND next_attempt_at <= {now}
            ORDER BY next_attempt_at, gps_location_id
            LIMIT 1 FOR UPDATE SKIP LOCKED
            """).ToListAsync(cancellationToken);
        var delivery = pending.FirstOrDefault();
        if (delivery is null) return false;

        var location = await db.GpsLocations.AsNoTracking()
            .SingleAsync(x => x.Id == delivery.GpsLocationId, cancellationToken);
        var update = new DriverLocationUpdated(location.Id, location.TripId, location.DriverId,
            location.Latitude, location.Longitude, location.AccuracyMeters, location.RecordedAt,
            location.Source == Logistics.Domain.Enums.GpsSource.Simulated,location.ReceivedAt);
        try
        {
            await publisher.PublishLocationAsync(update, cancellationToken);
            delivery.PublishedAt = clock.GetUtcNow();
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
        catch (Exception error)
        {
            delivery.AttemptCount++;
            delivery.NextAttemptAt = clock.GetUtcNow().Add(RetryDelay(delivery.AttemptCount));
            logger.LogWarning(error, "GPS realtime event {GpsLocationId} failed; attempt {AttemptCount}",
                delivery.GpsLocationId, delivery.AttemptCount);
        }
        await db.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return true;
    }

    internal static TimeSpan RetryDelay(int attemptCount) =>
        TimeSpan.FromSeconds(Math.Min(60, Math.Pow(2, Math.Min(attemptCount, 6))));
}
