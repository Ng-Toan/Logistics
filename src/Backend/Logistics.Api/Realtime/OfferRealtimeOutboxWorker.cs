using Logistics.Application.Realtime;
using Logistics.Contracts.Realtime;
using Logistics.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace Logistics.Api.Realtime;

internal sealed class OfferRealtimeOutboxWorker(
    IServiceScopeFactory scopes, TimeProvider clock, ILogger<OfferRealtimeOutboxWorker> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await using var scope = scopes.CreateAsyncScope();
                var lifecycle = scope.ServiceProvider.GetRequiredService<IAssignmentOfferLifecycle>();
                var expired = await lifecycle.ExpireOneAsync(stoppingToken);
                var delivered = await ProcessOneAsync(stoppingToken);
                if (!expired && !delivered) await Task.Delay(TimeSpan.FromSeconds(2), stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { break; }
            catch (Exception error)
            {
                logger.LogError(error, "Offer realtime worker failed; retrying");
                await Task.Delay(TimeSpan.FromSeconds(5), stoppingToken);
            }
        }
    }

    internal async Task<bool> ProcessOneAsync(CancellationToken cancellationToken)
    {
        await using var scope = scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<LogisticsDbContext>();
        var publisher = scope.ServiceProvider.GetRequiredService<IRealtimeEventPublisher>();
        await using var tx = await db.Database.BeginTransactionAsync(cancellationToken);
        var now = clock.GetUtcNow();
        var pending = await db.OfferRealtimeOutbox.FromSqlInterpolated($"""
            SELECT * FROM public.offer_realtime_outbox
            WHERE published_at IS NULL AND next_attempt_at <= {now}
            ORDER BY next_attempt_at, assignment_offer_id
            LIMIT 1 FOR UPDATE SKIP LOCKED
            """).ToListAsync(cancellationToken);
        var delivery = pending.FirstOrDefault();
        if (delivery is null) return false;
        var offer = await db.AssignmentOffers.AsNoTracking()
            .Where(o => o.Id == delivery.AssignmentOfferId)
            .Select(o => new { o.Id, o.TripId, o.DriverId, o.Status, o.ExpiresAt, AccountId = o.Driver.AccountId })
            .SingleAsync(cancellationToken);
        try
        {
            if (delivery.EventKind == "NEW_ASSIGNMENT")
                await publisher.PublishNewAssignmentAsync(offer.AccountId,
                    new NewAssignmentReceived(offer.Id, offer.TripId, offer.DriverId, offer.ExpiresAt), cancellationToken);
            else if (delivery.EventKind == "ASSIGNMENT_EXPIRED")
                await publisher.PublishAssignmentExpiredAsync(offer.AccountId,
                    new AssignmentExpired(offer.Id, offer.TripId, offer.DriverId, delivery.CreatedAt), cancellationToken);
            else throw new InvalidOperationException("Unknown offer realtime event kind.");
            delivery.PublishedAt = clock.GetUtcNow();
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
        catch (Exception error)
        {
            delivery.AttemptCount++;
            delivery.NextAttemptAt = clock.GetUtcNow().Add(GpsRealtimeOutboxWorker.RetryDelay(delivery.AttemptCount));
            logger.LogWarning(error, "Offer realtime event {OfferId}/{Kind} failed; attempt {Attempt}",
                delivery.AssignmentOfferId, delivery.EventKind, delivery.AttemptCount);
        }
        await db.SaveChangesAsync(cancellationToken);
        await tx.CommitAsync(cancellationToken);
        return true;
    }
}
