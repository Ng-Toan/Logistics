using Logistics.Domain.Entities;
using Logistics.Domain.Enums;
using Microsoft.EntityFrameworkCore;

namespace Logistics.Infrastructure.Trips;

internal sealed partial class TripPlanningService
{
    private async Task<bool> CompanyWorkUnresolvedAsync(Trip trip, CancellationToken ct, CandidateBatchInput? batch = null)
    {
        var handovers = batch is not null
            ? (batch.ReturnHandoversByTripId.TryGetValue(trip.Id, out var loadedHandovers) ? loadedHandovers : [])
            : await db.ReturnHandovers.AsNoTracking().Where(h => h.TripId == trip.Id).ToArrayAsync(ct);
        if (handovers.Any(h => trip.WorkCompletedAt is null || h.CompanyAddress is null
            || h.Status is not (ReturnHandoverStatus.HandedOver or ReturnHandoverStatus.Confirmed)
            || h.HandedOverAt != trip.WorkCompletedAt || h.CompanyLatitude != trip.WorkEndLatitude || h.CompanyLongitude != trip.WorkEndLongitude))
        {
            return true;
        }

        // Completed customer stops do not release the driver. An explicit finish (or
        // legacy actual completion) is still required, even if no cargo remains.
        if (trip.ActualStartAt is null || trip.WorkCompletedAt is not null || trip.CompletedAt is not null)
        {
            return false;
        }

        var stops = batch is not null
            ? (batch.TripStopsByTripId.TryGetValue(trip.Id, out var loadedStops) ? loadedStops : [])
            : await db.TripStops.AsNoTracking().Where(s => s.TripId == trip.Id).ToArrayAsync(ct);
        var hasCargoResults = trip.CustomerCompletedAt is not null
            || (batch is not null
                ? batch.TripsWithStopCargoResults.Contains(trip.Id)
                : await db.StopCargoResults.AnyAsync(r => r.TripStop.TripId == trip.Id, ct));
        return hasCargoResults
            && stops.Length > 0
            && stops.All(s => s.CompletedAt != null
                && s.Status is TripStopStatus.Completed or TripStopStatus.Partial or TripStopStatus.Failed);
    }
}
