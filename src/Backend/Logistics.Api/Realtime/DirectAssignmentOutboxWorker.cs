using Logistics.Application.Realtime;
using Logistics.Contracts.Realtime;
using Logistics.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace Logistics.Api.Realtime;

internal sealed class DirectAssignmentOutboxWorker(IServiceScopeFactory scopes, ILogger<DirectAssignmentOutboxWorker> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try { await ProcessOneAsync(stoppingToken); }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { break; }
            catch (Exception error) { logger.LogWarning(error, "Direct assignment notification will retry"); }
            try { await Task.Delay(TimeSpan.FromSeconds(2), stoppingToken); }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { break; }
        }
    }

    internal async Task ProcessOneAsync(CancellationToken token)
    {
        await using var scope = scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<LogisticsDbContext>();
        await using var transaction = await db.Database.BeginTransactionAsync(token);
        var pending = await db.Database.SqlQueryRaw<AssignmentNotice>("""
            SELECT o.assignment_id AS "AssignmentId", o.driver_account_id AS "AccountId",
                   a.trip_id AS "TripId", a.driver_id AS "DriverId", a.assigned_at AS "AssignedAt", a.is_current AS "IsCurrent"
            FROM public.direct_assignment_outbox o JOIN public.trip_assignments a ON a.trip_assignment_id=o.assignment_id
            WHERE o.published_at IS NULL ORDER BY o.assignment_id LIMIT 1 FOR UPDATE OF o SKIP LOCKED
            """).ToListAsync(token);
        if (pending.FirstOrDefault() is not { } notice) return;
        if (notice.IsCurrent)
            await scope.ServiceProvider.GetRequiredService<IRealtimeEventPublisher>().PublishDriverAssignedAsync(notice.AccountId,
                new DriverAssigned(notice.AssignmentId, notice.TripId, notice.DriverId, notice.AssignedAt), token);
        await db.Database.ExecuteSqlInterpolatedAsync($"UPDATE public.direct_assignment_outbox SET published_at=CURRENT_TIMESTAMP WHERE assignment_id={notice.AssignmentId}", token);
        await transaction.CommitAsync(token);
    }

    internal sealed class AssignmentNotice
    {
        public long AssignmentId { get; set; }
        public long AccountId { get; set; }
        public long TripId { get; set; }
        public long DriverId { get; set; }
        public DateTimeOffset AssignedAt { get; set; }
        public bool IsCurrent { get; set; }
    }
}
