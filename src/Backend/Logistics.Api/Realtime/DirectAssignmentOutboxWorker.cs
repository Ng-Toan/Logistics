using Logistics.Application.Realtime;
using Logistics.Contracts.Realtime;
using Logistics.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace Logistics.Api.Realtime;

internal enum DirectAssignmentProcessResult
{
    Empty,
    Published,
    Deferred
}

// At-least-once delivery with AssignmentId as the stable event identity.
internal sealed class DirectAssignmentOutboxWorker(
    IServiceScopeFactory scopes,
    ILogger<DirectAssignmentOutboxWorker> logger,
    TimeProvider? clock = null) : BackgroundService
{
    private const int MaxDrainPerCycle = 100;
    private const int MaxBackoffExponent = 8;
    private const int MaxBackoffSeconds = 300;
    private const int MaxErrorLength = 500;
    private static readonly TimeSpan FinalizationTimeout = TimeSpan.FromSeconds(5);

    private TimeProvider Clock => clock ?? TimeProvider.System;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            for (var i = 0; i < MaxDrainPerCycle && !stoppingToken.IsCancellationRequested; i++)
            {
                DirectAssignmentProcessResult result;
                try
                {
                    result = await ProcessOneAsync(stoppingToken);
                }
                catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
                {
                    return;
                }
                catch (Exception error) when (error is not OutOfMemoryException)
                {
                    logger.LogWarning(error, "Direct assignment notification cycle failed and will retry.");
                    break;
                }

                if (result == DirectAssignmentProcessResult.Empty)
                {
                    break;
                }
            }

            try
            {
                await Task.Delay(TimeSpan.FromSeconds(2), stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
        }
    }

    internal async Task<DirectAssignmentProcessResult> ProcessOneAsync(CancellationToken token)
    {
        var now = Clock.GetUtcNow();
        await using var scope = scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<LogisticsDbContext>();
        await using var transaction = await db.Database.BeginTransactionAsync(token);

        var pending = await db.Database.SqlQuery<AssignmentNotice>($"""
            SELECT o.assignment_id AS "AssignmentId",
                   o.driver_account_id AS "AccountId",
                   o.attempt_count AS "AttemptCount",
                   a.trip_id AS "TripId",
                   a.driver_id AS "DriverId",
                   a.assigned_at AS "AssignedAt",
                   a.is_current AS "IsCurrent"
            FROM public.direct_assignment_outbox o
            JOIN public.trip_assignments a ON a.trip_assignment_id = o.assignment_id
            WHERE o.published_at IS NULL
              AND o.next_attempt_at <= {now}
            ORDER BY o.next_attempt_at, o.assignment_id
            LIMIT 1
            FOR UPDATE OF o SKIP LOCKED
            """).ToListAsync(token);

        if (pending.FirstOrDefault() is not { } notice)
        {
            await transaction.RollbackAsync(CancellationToken.None);
            return DirectAssignmentProcessResult.Empty;
        }

        if (notice.IsCurrent)
        {
            try
            {
                var publisher = scope.ServiceProvider.GetRequiredService<IRealtimeEventPublisher>();
                await publisher.PublishDriverAssignedAsync(
                    notice.AccountId,
                    new DriverAssigned(notice.AssignmentId, notice.TripId, notice.DriverId, notice.AssignedAt),
                    token);
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                await transaction.RollbackAsync(CancellationToken.None);
                throw;
            }
            catch (Exception error) when (error is not OutOfMemoryException)
            {
                var delay = ComputeBackoffDelay(notice.AttemptCount);
                var nextAttemptAt = Clock.GetUtcNow().Add(delay);
                var lastError = SanitizeError(error);

                using var finalizeCts = new CancellationTokenSource(FinalizationTimeout);
                await db.Database.ExecuteSqlInterpolatedAsync($"""
                    UPDATE public.direct_assignment_outbox
                    SET attempt_count = attempt_count + 1,
                        next_attempt_at = {nextAttemptAt},
                        last_error = {lastError}
                    WHERE assignment_id = {notice.AssignmentId}
                    """, finalizeCts.Token);
                await transaction.CommitAsync(finalizeCts.Token);

                logger.LogWarning(
                    "Deferred direct assignment notification {AssignmentId} for {DelaySeconds}s ({ErrorType}).",
                    notice.AssignmentId,
                    (int)delay.TotalSeconds,
                    error.GetType().Name);
                return DirectAssignmentProcessResult.Deferred;
            }
        }

        var publishedAt = Clock.GetUtcNow();
        using var ackCts = new CancellationTokenSource(FinalizationTimeout);
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            UPDATE public.direct_assignment_outbox
            SET published_at = {publishedAt},
                last_error = NULL
            WHERE assignment_id = {notice.AssignmentId}
            """, ackCts.Token);
        await transaction.CommitAsync(ackCts.Token);
        return DirectAssignmentProcessResult.Published;
    }

    internal static TimeSpan ComputeBackoffDelay(int currentAttemptCount)
    {
        var exponent = Math.Min(Math.Max(currentAttemptCount, 0), MaxBackoffExponent);
        var seconds = Math.Min(MaxBackoffSeconds, 1 << exponent);
        return TimeSpan.FromSeconds(seconds);
    }

    private static string SanitizeError(Exception error)
    {
        var message = $"{error.GetType().Name}: {error.Message}".Replace('\r', ' ').Replace('\n', ' ').Trim();
        return message.Length <= MaxErrorLength ? message : message[..MaxErrorLength];
    }

    internal sealed class AssignmentNotice
    {
        public long AssignmentId { get; set; }
        public long AccountId { get; set; }
        public int AttemptCount { get; set; }
        public long TripId { get; set; }
        public long DriverId { get; set; }
        public DateTimeOffset AssignedAt { get; set; }
        public bool IsCurrent { get; set; }
    }
}
