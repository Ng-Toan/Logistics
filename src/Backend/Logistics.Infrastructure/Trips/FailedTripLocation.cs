using Logistics.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace Logistics.Infrastructure.Trips;

// Both planning and departure consume the same SQL evidence, never a planned or GPS point.
internal static class FailedTripLocation
{
    internal sealed record Evidence(DateTimeOffset At,decimal Latitude,decimal Longitude,string Address);
    private sealed record BatchEvidenceRow(long TripId, long DriverId, DateTimeOffset At, decimal Latitude, decimal Longitude, string Address);

    internal static Task<Evidence?> ReadAsync(LogisticsDbContext db,long trip,long driver,CancellationToken ct)=>
        db.Database.SqlQuery<Evidence>($"SELECT * FROM public.log39_failed_endpoint({trip},{driver})").SingleOrDefaultAsync(ct);

    internal static async Task<IReadOnlyDictionary<(long TripId, long DriverId), Evidence>> ReadManyAsync(
        LogisticsDbContext db,
        IReadOnlyList<(long TripId, long DriverId)> pairs,
        CancellationToken ct)
    {
        if (pairs.Count == 0 || !db.Database.IsNpgsql())
        {
            return new Dictionary<(long TripId, long DriverId), Evidence>();
        }

        var distinctPairs = pairs.Distinct().ToArray();
        var tripIds = distinctPairs.Select(p => p.TripId).ToArray();
        var driverIds = distinctPairs.Select(p => p.DriverId).ToArray();
        var rows = await db.Database.SqlQuery<BatchEvidenceRow>($"""
            SELECT p.trip_id AS "TripId", p.driver_id AS "DriverId", e."At", e."Latitude", e."Longitude", e."Address"
            FROM unnest({tripIds}, {driverIds}) AS p(trip_id, driver_id)
            CROSS JOIN LATERAL public.log39_failed_endpoint(p.trip_id, p.driver_id) AS e
            """).ToArrayAsync(ct);

        return rows.ToDictionary(
            r => (r.TripId, r.DriverId),
            r => new Evidence(r.At, r.Latitude, r.Longitude, r.Address));
    }

    // Only a proven later actual job can supersede a missing historical position.
    // This is a termination boundary, never successful completion or a location fix.
    internal static Task<DateTimeOffset?> ReadHistoricalEndAsync(LogisticsDbContext db,long trip,long driver,CancellationToken ct)=>
        db.Database.SqlQuery<DateTimeOffset?>($"SELECT public.log39_failed_history_end({trip},{driver}) AS \"Value\"").SingleAsync(ct);
}
