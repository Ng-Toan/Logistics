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
                var counts = await CleanupAsync(db, clock.GetUtcNow(), ct, settings.GpsRetentionHours);
                logger.LogInformation("GPS retention removed {OutboxCount} delivered events and {GpsCount} expired samples", counts.Outbox, counts.Gps);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { break; }
            catch (Exception ex) { logger.LogError(ex, "GPS retention batch failed"); }
            await Task.Delay(TimeSpan.FromMinutes(15), ct);
        }
    }
    internal static async Task<(int Outbox, int Gps)> CleanupAsync(LogisticsDbContext db, DateTimeOffset now, CancellationToken ct, int retentionHours = 24)
    {
                var outbox = await db.Database.ExecuteSqlInterpolatedAsync($"""
                    DELETE FROM public.gps_realtime_outbox WHERE gps_location_id IN
                    (SELECT gps_location_id FROM public.gps_realtime_outbox WHERE published_at<={now.AddHours(-1)}
                     ORDER BY published_at LIMIT 500 FOR UPDATE SKIP LOCKED)
                    """, ct);
                var gps = await db.Database.ExecuteSqlInterpolatedAsync($"""
                    DELETE FROM public.gps_locations WHERE gps_location_id IN
                    (SELECT g.gps_location_id FROM public.gps_locations g JOIN public.trips t ON t.trip_id=g.trip_id
                     WHERE (t.work_completed_at<={now.AddHours(-retentionHours)}
                       OR (t.work_completed_at IS NULL AND t.status='COMPLETED' AND t.completed_at<={now.AddHours(-retentionHours)}
                         AND NOT public.company_work_unresolved(t.trip_id)
                         AND EXISTS(SELECT 1 FROM public.trip_assignments a WHERE a.trip_id=t.trip_id
                           AND public.has_actual_completion_log30(t.trip_id,a.driver_id))))
                     AND NOT EXISTS(SELECT 1 FROM public.gps_realtime_outbox o WHERE o.gps_location_id=g.gps_location_id)
                     ORDER BY g.gps_location_id LIMIT 500 FOR UPDATE OF g SKIP LOCKED)
                    """, ct);
        return (outbox,gps);
    }
}
