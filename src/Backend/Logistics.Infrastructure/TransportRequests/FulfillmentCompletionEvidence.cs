using Logistics.Contracts.TransportRequests;
using Logistics.Domain.Entities;
using Logistics.Domain.Enums;
using Logistics.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace Logistics.Infrastructure.TransportRequests;

// Timestamp projection of the shared fulfillment decision, never a second status evaluator.
public sealed record FulfillmentCompletionEvidence(
    DateTimeOffset? CustomerFinishedAt,
    DateTimeOffset? OperationsFinishedAt,
    string? Issue)
{
    public static async Task<FulfillmentCompletionEvidence> ReadAsync(
        LogisticsDbContext db,
        RequestFulfillment progress,
        DateTimeOffset now,
        CancellationToken ct)
    {
        var results = await ReadManyAsync(db, [progress], now, ct);
        return results[progress.RequestId];
    }

    public static async Task<IReadOnlyDictionary<long, FulfillmentCompletionEvidence>> ReadManyAsync(
        LogisticsDbContext db,
        IReadOnlyCollection<RequestFulfillment> progresses,
        DateTimeOffset now,
        CancellationToken ct)
    {
        var results = new Dictionary<long, FulfillmentCompletionEvidence>(progresses.Count);
        if (progresses.Count == 0)
        {
            return results;
        }

        var uniqueProgresses = progresses.DistinctBy(p => p.RequestId).ToArray();
        var eligibleExecutions = new List<(RequestFulfillment Progress, FulfillmentExecution[] Executions)>();
        var tripIdSet = new HashSet<long>();

        foreach (var progress in uniqueProgresses)
        {
            if (!progress.TransportCompleted || progress.NeedsStatusReconciliation)
            {
                var blockers = string.Join(", ", progress.CompletionBlockers.Append("FulfillmentNotReconciled"));
                results[progress.RequestId] = new FulfillmentCompletionEvidence(null, null, blockers);
                continue;
            }

            var executions = progress.Executions
                .Where(e => e.TripId != null)
                .DistinctBy(e => e.TripId)
                .ToArray();

            if (executions.Length == 0 || executions.Any(e => !e.OperationallyCompleted))
            {
                results[progress.RequestId] = new FulfillmentCompletionEvidence(null, null, "PendingOperationalCompletion");
                continue;
            }

            eligibleExecutions.Add((progress, executions));
            foreach (var execution in executions)
            {
                tripIdSet.Add(execution.TripId!.Value);
            }
        }

        if (tripIdSet.Count == 0)
        {
            return results;
        }

        var allTripIds = tripIdSet.ToArray();
        var trips = new Dictionary<long, Trip>(allTripIds.Length);
        var handoversByTrip = new Dictionary<long, List<HandoverDates>>();
        var failedDates = new Dictionary<long, DateTimeOffset?>();
        var stopsByTrip = new Dictionary<long, List<StopDates>>();

        foreach (var chunk in allTripIds.Chunk(500))
        {
            var chunkTrips = await db.Trips
                .AsNoTracking()
                .Where(t => chunk.Contains(t.Id))
                .ToArrayAsync(ct);

            foreach (var trip in chunkTrips)
            {
                trips[trip.Id] = trip;
            }

            var chunkHandovers = await db.ReturnHandovers
                .AsNoTracking()
                .Where(h => chunk.Contains(h.TripId))
                .Select(h => new HandoverDates(h.TripId, h.HandedOverAt, h.ConfirmedAt))
                .ToArrayAsync(ct);

            foreach (var handover in chunkHandovers)
            {
                if (!handoversByTrip.TryGetValue(handover.TripId, out var list))
                {
                    list = [];
                    handoversByTrip[handover.TripId] = list;
                }

                list.Add(handover);
            }

            if (db.Database.IsNpgsql())
            {
                // JSON extraction also works before LOG-39 adds failed_at. Do not alter its failure evidence.
                var dates = await db.Database
                    .SqlQuery<FailureDate>(
                        $"SELECT trip_id AS \"TripId\", (to_jsonb(t)->>'failed_at')::timestamptz AS \"FailedAt\" FROM public.trips t WHERE trip_id=ANY({chunk})")
                    .ToArrayAsync(ct);

                foreach (var date in dates)
                {
                    failedDates[date.TripId] = date.FailedAt;
                }
            }

            var chunkStops = await db.TripStops
                .AsNoTracking()
                .Where(s =>
                    chunk.Contains(s.TripId)
                    && s.StopType == StopType.Delivery
                    && !s.SkippedNoCargo
                    && (s.Status == TripStopStatus.Completed || s.Status == TripStopStatus.Partial))
                .Select(s => new StopDates(s.TripId, s.Status, s.CompletedAt))
                .ToArrayAsync(ct);

            foreach (var stop in chunkStops)
            {
                if (!stopsByTrip.TryGetValue(stop.TripId, out var list))
                {
                    list = [];
                    stopsByTrip[stop.TripId] = list;
                }

                list.Add(stop);
            }
        }

        foreach (var (progress, executions) in eligibleExecutions)
        {
            results[progress.RequestId] = Project(executions, trips, handoversByTrip, failedDates, stopsByTrip, now);
        }

        return results;
    }

    private static FulfillmentCompletionEvidence Project(
        FulfillmentExecution[] executions,
        IReadOnlyDictionary<long, Trip> trips,
        IReadOnlyDictionary<long, List<HandoverDates>> handoversByTrip,
        IReadOnlyDictionary<long, DateTimeOffset?> failedDates,
        IReadOnlyDictionary<long, List<StopDates>> stopsByTrip,
        DateTimeOffset now)
    {
        var operationDates = new List<DateTimeOffset>(executions.Length);
        var stops = new List<StopDates>();

        foreach (var execution in executions)
        {
            var id = execution.TripId!.Value;
            if (!trips.TryGetValue(id, out var trip))
            {
                return new FulfillmentCompletionEvidence(null, null, "MissingTripEvidence");
            }

            var failed = string.Equals(execution.TripStatus, "FAILED", StringComparison.OrdinalIgnoreCase);
            var at = failed
                ? failedDates.GetValueOrDefault(id)
                : trip.WorkCompletedAt ?? trip.CompletedAt;

            if (handoversByTrip.TryGetValue(id, out var tripHandovers))
            {
                var handoverDates = tripHandovers.SelectMany(h => new[] { h.HandedOverAt, h.ConfirmedAt });
                at = handoverDates.Append(at).Max();
            }

            if (at == null || at > now)
            {
                return new FulfillmentCompletionEvidence(null, null, "MissingOperationalCompletionTime");
            }

            operationDates.Add(at.Value);

            if (stopsByTrip.TryGetValue(id, out var tripStops))
            {
                stops.AddRange(tripStops);
            }
        }

        var customerAt = stops.Count > 0
            && stops.All(s =>
                s.CompletedAt != null
                && s.CompletedAt <= now
                && s.Status is TripStopStatus.Completed or TripStopStatus.Partial)
            ? stops.Max(s => s.CompletedAt)
            : null;

        return new FulfillmentCompletionEvidence(
            customerAt,
            operationDates.Max(),
            customerAt == null ? "MissingDeliveryCompletionTime" : null);
    }

    private sealed record HandoverDates(long TripId, DateTimeOffset? HandedOverAt, DateTimeOffset? ConfirmedAt);

    private sealed record StopDates(long TripId, TripStopStatus Status, DateTimeOffset? CompletedAt);

    private sealed class FailureDate
    {
        public long TripId { get; set; }
        public DateTimeOffset? FailedAt { get; set; }
    }
}
