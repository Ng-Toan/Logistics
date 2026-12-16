using Logistics.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace Logistics.Infrastructure.Trips;

// Both planning and departure consume the same SQL evidence, never a planned or GPS point.
internal static class FailedTripLocation
{
    internal sealed record Evidence(DateTimeOffset At,decimal Latitude,decimal Longitude,string Address);
    internal static Task<Evidence?> ReadAsync(LogisticsDbContext db,long trip,long driver,CancellationToken ct)=>
        db.Database.SqlQuery<Evidence>($"SELECT * FROM public.log39_failed_endpoint({trip},{driver})").SingleOrDefaultAsync(ct);

    // Only a proven later actual job can supersede a missing historical position.
    // This is a termination boundary, never successful completion or a location fix.
    internal static Task<DateTimeOffset?> ReadHistoricalEndAsync(LogisticsDbContext db,long trip,long driver,CancellationToken ct)=>
        db.Database.SqlQuery<DateTimeOffset?>($"SELECT public.log39_failed_history_end({trip},{driver}) AS \"Value\"").SingleAsync(ct);
}
