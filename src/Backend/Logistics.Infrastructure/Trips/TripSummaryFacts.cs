using Logistics.Domain.Enums;
using Logistics.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace Logistics.Infrastructure.Trips;

internal static class TripSummaryFacts
{
    internal record Manifest(long LotId, decimal Quantity, decimal WeightKg);
    internal record Delivery(long LotId, decimal? Quantity, decimal? WeightKg, StopCargoResultStatus Status);
    internal record Assignment(string Name, DateTimeOffset AssignedAt, DateTimeOffset? StartedAt, DateTimeOffset? EndedAt, bool IsCurrent);
    internal record Facts(string Outcome, string? PerformedDriverName, bool HasAssignmentHistory);

    internal static async Task<Func<long, long, DateTimeOffset?, DateTimeOffset?, Facts>> LoadAsync(
        LogisticsDbContext db, long[] tripIds, long[] requestIds, CancellationToken ct)
    {
        var manifests = await db.CargoLots.Where(l => requestIds.Contains(l.RequestId))
            .Select(l => new { l.RequestId, Row = new Manifest(l.Id, l.Quantity, l.WeightKg),
                FailedTripId=db.Trips.Where(t=>tripIds.Contains(t.Id)&&t.RequestId==l.RequestId&&t.Status==TripStatus.Failed)
                    .Select(t=>t.Id).FirstOrDefault() }).ToListAsync(ct);
        var failed=manifests.Where(l=>l.FailedTripId>0).Select(l=>l.FailedTripId).ToHashSet();
        var lots=manifests.ToLookup(l=>l.RequestId,l=>l.Row);
        var deliveries = (await db.StopCargoResults
            .Where(r => tripIds.Contains(r.TripStop.TripId) && r.TripStop.StopType == StopType.Delivery)
            .Select(r => new { r.TripStop.TripId, Row = new Delivery(r.CargoLotId, r.ActualQuantity, r.ActualWeightKg, r.ResultStatus) })
            .ToListAsync(ct)).ToLookup(r => r.TripId, r => r.Row);
        var history = (await db.TripAssignments.Where(a => tripIds.Contains(a.TripId))
            .Select(a => new { a.TripId, Row = new Assignment(a.Driver.FullName, a.AssignedAt, a.StartedAt, a.EndedAt, a.IsCurrent) })
            .ToListAsync(ct)).ToLookup(a => a.TripId, a => a.Row);
        return (tripId, requestId, started, completed) =>
        {
            var assignments = history[tripId];
            if(failed.Contains(tripId))completed ??= assignments.Where(a=>!a.IsCurrent&&a.StartedAt!=null&&a.EndedAt!=null).Max(a=>a.EndedAt);
            var performed = assignments.Where(a => !a.IsCurrent && completed != null && a.EndedAt == completed
                && a.StartedAt >= a.AssignedAt && a.StartedAt >= started && a.StartedAt <= completed).Take(2).ToArray();
            var evidence = deliveries[tripId].ToLookup(r => r.LotId);
            var hasLots = false;
            var full = true;
            var any = false;
            var missing=false;
            foreach (var lot in lots[requestId])
            {
                hasLots = true;
                var actual = evidence[lot.LotId].Take(2).ToArray();
                if (actual.Length != 1 || actual[0].Status == StopCargoResultStatus.Pending
                    || actual[0].Quantity == null || actual[0].WeightKg == null)
                {
                    full = false;
                    missing=true;
                    continue;
                }
                full &= actual[0].Quantity == lot.Quantity && actual[0].WeightKg == lot.WeightKg;
                any |= actual[0].Quantity > 0 || actual[0].WeightKg > 0;
            }
            return new(!hasLots||missing&&!failed.Contains(tripId) ? "Unknown" : full ? "Full" : any ? "Partial" : "None",
                performed.Length == 1 ? performed[0].Name : null, assignments.Any());
        };
    }
}
