using Logistics.Contracts.TransportRequests;
using Logistics.Domain.Enums;
using Logistics.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace Logistics.Infrastructure.TransportRequests;

// Timestamp projection of the shared fulfillment decision, never a second status evaluator.
public sealed record FulfillmentCompletionEvidence(DateTimeOffset? CustomerFinishedAt, DateTimeOffset? OperationsFinishedAt, string? Issue)
{
    public static async Task<FulfillmentCompletionEvidence> ReadAsync(LogisticsDbContext db, RequestFulfillment progress,
        DateTimeOffset now, CancellationToken ct)
    {
        if (!progress.TransportCompleted || progress.NeedsStatusReconciliation)
            return new(null, null, string.Join(", ", progress.CompletionBlockers.Append("FulfillmentNotReconciled")));
        var executions = progress.Executions.Where(e => e.TripId != null).DistinctBy(e => e.TripId).ToArray();
        if (executions.Length == 0 || executions.Any(e => !e.OperationallyCompleted))
            return new(null, null, "PendingOperationalCompletion");
        var ids = executions.Select(e => e.TripId!.Value).ToArray();
        var trips = await db.Trips.AsNoTracking().Where(t => ids.Contains(t.Id)).ToDictionaryAsync(t => t.Id, ct);
        var handovers = await db.ReturnHandovers.AsNoTracking().Where(h => ids.Contains(h.TripId))
            .Select(h => new { h.TripId, h.HandedOverAt, h.ConfirmedAt }).ToArrayAsync(ct);
        var failedDates = new Dictionary<long, DateTimeOffset?>();
        if (db.Database.IsNpgsql())
        {
            // JSON extraction also works before LOG-39 adds failed_at. Do not alter its failure evidence.
            var dates = await db.Database.SqlQuery<FailureDate>($"SELECT trip_id AS \"TripId\", (to_jsonb(t)->>'failed_at')::timestamptz AS \"FailedAt\" FROM public.trips t WHERE trip_id=ANY({ids})").ToArrayAsync(ct);
            failedDates = dates.ToDictionary(t => t.TripId, t => t.FailedAt);
        }
        var operationDates = new List<DateTimeOffset>();
        foreach (var execution in executions)
        {
            var id = execution.TripId!.Value;
            if (!trips.TryGetValue(id, out var trip)) return new(null, null, "MissingTripEvidence");
            var failed = string.Equals(execution.TripStatus, "FAILED", StringComparison.OrdinalIgnoreCase);
            var at = failed ? failedDates.GetValueOrDefault(id) : trip.WorkCompletedAt ?? trip.CompletedAt;
            var handoverDates = handovers.Where(h => h.TripId == id).SelectMany(h => new[] { h.HandedOverAt, h.ConfirmedAt });
            at = handoverDates.Append(at).Max();
            if (at == null || at > now) return new(null, null, "MissingOperationalCompletionTime");
            operationDates.Add(at.Value);
        }
        var stops = await db.TripStops.AsNoTracking().Where(s => ids.Contains(s.TripId) && s.StopType == StopType.Delivery && !s.SkippedNoCargo && (s.Status == TripStopStatus.Completed || s.Status == TripStopStatus.Partial))
            .Select(s => new { s.Status, s.CompletedAt }).ToArrayAsync(ct);
        var customerAt = stops.Length > 0 && stops.All(s => s.CompletedAt != null && s.CompletedAt <= now &&
            s.Status is TripStopStatus.Completed or TripStopStatus.Partial) ? stops.Max(s => s.CompletedAt) : null;
        return new(customerAt, operationDates.Max(), customerAt == null ? "MissingDeliveryCompletionTime" : null);
    }
    private sealed class FailureDate
    {
        public long TripId { get; set; }
        public DateTimeOffset? FailedAt { get; set; }
    }
}
