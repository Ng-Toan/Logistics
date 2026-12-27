using Logistics.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace Logistics.Api.Realtime;

// One bounded batch every 15 minutes; unfinished work and undelivered outbox references survive.
internal sealed class GpsRetentionWorker(IServiceScopeFactory scopes, TimeProvider clock, ILogger<GpsRetentionWorker> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                await using var scope = scopes.CreateAsyncScope();
                var db = scope.ServiceProvider.GetRequiredService<LogisticsDbContext>();
                var settings = await scope.ServiceProvider.GetRequiredService<Logistics.Application.Settings.ISystemSettingsReader>().ReadAsync(ct);
                var now = clock.GetUtcNow();
                var counts = await CleanupAsync(db, now, ct, settings.GpsRetentionHours);
                var assignments = await CleanupDirectAssignmentOutboxAsync(db, now, ct);
                logger.LogInformation(
                    "GPS retention removed {OutboxCount} delivered GPS events, {GpsCount} expired samples, and {AssignmentOutboxCount} published assignment events",
                    counts.Outbox,
                    counts.Gps,
                    assignments);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                logger.LogError(ex, "GPS retention batch failed");
            }

            try
            {
                await Task.Delay(TimeSpan.FromMinutes(15), ct);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                break;
            }
        }
    }

    internal static async Task<(int Outbox, int Gps)> CleanupAsync(
        LogisticsDbContext db,
        DateTimeOffset now,
        CancellationToken ct,
        int retentionHours = 24)
    {
        var cutoff = now.AddHours(-retentionHours);
        var outbox = await db.Database.ExecuteSqlInterpolatedAsync($"""
            DELETE FROM public.gps_realtime_outbox
            WHERE gps_location_id IN (
                SELECT gps_location_id
                FROM public.gps_realtime_outbox
                WHERE published_at <= {now.AddHours(-1)}
                ORDER BY published_at
                LIMIT 500
                FOR UPDATE SKIP LOCKED
            )
            """, ct);
        var gps = await db.Database.ExecuteSqlInterpolatedAsync($"""
            DELETE FROM public.gps_locations
            WHERE gps_location_id IN (
                SELECT g.gps_location_id
                FROM public.gps_locations g
                JOIN public.trips t ON t.trip_id = g.trip_id
                WHERE (
                    t.work_completed_at <= {cutoff}
                    OR (
                        t.work_completed_at IS NULL
                        AND t.status = 'COMPLETED'
                        AND t.completed_at <= {cutoff}
                        AND NOT public.company_work_unresolved(t.trip_id)
                        AND EXISTS (
                            SELECT 1
                            FROM public.trip_assignments a
                            WHERE a.trip_id = t.trip_id
                              AND public.has_actual_completion_log30(t.trip_id, a.driver_id)
                        )
                    )
                    OR (
                        t.status = 'FAILED'
                        AND t.failed_at <= {cutoff}
                        AND public.log39_failed_operations_done(t.trip_id)
                    )
                    OR (
                        t.status = 'CANCELLED'
                        AND t.updated_at <= {cutoff}
                    )
                )
                AND NOT EXISTS (
                    SELECT 1
                    FROM public.gps_realtime_outbox o
                    WHERE o.gps_location_id = g.gps_location_id
                )
                ORDER BY g.gps_location_id
                LIMIT 500
                FOR UPDATE OF g SKIP LOCKED
            )
            """, ct);
        return (outbox, gps);
    }

    internal static async Task<int> CleanupDirectAssignmentOutboxAsync(
        LogisticsDbContext db,
        DateTimeOffset now,
        CancellationToken ct,
        int retentionHours = 24)
    {
        var cutoff = now.AddHours(-retentionHours);
        return await db.Database.ExecuteSqlInterpolatedAsync($"""
            DELETE FROM public.direct_assignment_outbox
            WHERE assignment_id IN (
                SELECT assignment_id
                FROM public.direct_assignment_outbox
                WHERE published_at <= {cutoff}
                ORDER BY published_at
                LIMIT 500
                FOR UPDATE SKIP LOCKED
            )
            """, ct);
    }
}
