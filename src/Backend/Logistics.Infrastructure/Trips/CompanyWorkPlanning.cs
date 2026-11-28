using Logistics.Domain.Entities;
using Logistics.Domain.Enums;
using Microsoft.EntityFrameworkCore;

namespace Logistics.Infrastructure.Trips;

internal sealed partial class TripPlanningService
{
    private async Task<bool> CompanyWorkUnresolvedAsync(Trip trip, CancellationToken ct)
    {
        var handovers = await db.ReturnHandovers.AsNoTracking().Where(h => h.TripId == trip.Id).ToArrayAsync(ct);
        if (handovers.Any(h => trip.WorkCompletedAt is null || h.CompanyAddress is null
            || h.Status is not (ReturnHandoverStatus.HandedOver or ReturnHandoverStatus.Confirmed)
            || h.HandedOverAt != trip.WorkCompletedAt || h.CompanyLatitude != trip.WorkEndLatitude || h.CompanyLongitude != trip.WorkEndLongitude)) return true;
        // Completed customer stops do not release the driver. An explicit finish (or
        // legacy actual completion) is still required, even if no cargo remains.
        if (trip.ActualStartAt is null || trip.WorkCompletedAt is not null || trip.CompletedAt is not null) return false;
        var stops = await db.TripStops.AsNoTracking().Where(s => s.TripId == trip.Id).ToArrayAsync(ct);
        return (trip.CustomerCompletedAt is not null || await db.StopCargoResults.AnyAsync(r => r.TripStop.TripId == trip.Id, ct))
            && stops.Length > 0 && stops.All(s => s.CompletedAt != null
            && s.Status is TripStopStatus.Completed or TripStopStatus.Partial or TripStopStatus.Failed);
    }
}
