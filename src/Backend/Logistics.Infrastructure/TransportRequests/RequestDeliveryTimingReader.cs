using Logistics.Contracts.TransportRequests;
using Logistics.Domain.Enums;
using Logistics.Infrastructure.Dashboard;
using Logistics.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace Logistics.Infrastructure.TransportRequests;

public sealed record RequestDeliveryTiming(long RootId, string RequestCode, long? TripId, string TripCode,
    DateTimeOffset? RequestedAt, DateTimeOffset? FinishedAt, bool Started)
{
    public bool? OnTime => RequestedAt is { } deadline && FinishedAt is { } finished ? finished <= deadline : null;
}

public sealed class RequestDeliveryTimingReader(LogisticsDbContext db, IDashboardCompletionReader? completion = null)
{
    public async Task<IReadOnlyList<RequestDeliveryTiming>> ReadAsync(DateTimeOffset now, CancellationToken ct)
    {
        var roots = await db.TransportRequests.AsNoTracking().Where(r => r.DeletedAt == null &&
            r.ParentRequestId == null && r.RequestType == TransportRequestType.Normal && r.Status != TransportRequestStatus.Cancelled)
            .Select(r => new { r.Id, r.RequestCode, r.RequestedDeliveryAt }).ToArrayAsync(ct);
        if (roots.Length == 0)
        {
            return [];
        }

        var rootIds = roots.Select(r => r.Id).ToArray();
        var rootTrips = (await db.Trips.AsNoTracking()
            .Where(t => rootIds.Contains(t.RequestId))
            .OrderBy(t => t.Id)
            .Select(t => new { t.Id, t.RequestId, t.TripCode, t.ActualStartAt })
            .ToArrayAsync(ct))
            .DistinctBy(t => t.RequestId)
            .ToDictionary(t => t.RequestId);
        var result = new List<RequestDeliveryTiming>();
        foreach (var batch in roots.Chunk(100))
        {
            var ids = batch.Select(r => r.Id).ToArray();
            var evidence = completion == null
                ? await RequestFulfillmentService.LoadAsync(db, ids, null, ct)
                : await completion.ReadAsync(ids, ct);

            var batchProgresses = batch
                .Select(r => evidence.TryGetValue(r.Id, out var p) ? p : null)
                .Where(p => p != null)
                .Cast<RequestFulfillment>()
                .ToArray();

            var datesByRequestId = batchProgresses.Length == 0
                ? new Dictionary<long, FulfillmentCompletionEvidence>()
                : await FulfillmentCompletionEvidence.ReadManyAsync(db, batchProgresses, now, ct);

            foreach (var root in batch)
            {
                evidence.TryGetValue(root.Id, out var progress);
                FulfillmentCompletionEvidence? dates = null;
                if (progress != null)
                {
                    datesByRequestId.TryGetValue(progress.RequestId, out dates);
                }

                var trip = progress?.Executions.LastOrDefault(e => e.TripId != null);
                rootTrips.TryGetValue(root.Id, out var rootTrip);
                result.Add(new(
                    root.Id,
                    root.RequestCode,
                    trip?.TripId ?? rootTrip?.Id,
                    trip?.TripCode ?? rootTrip?.TripCode ?? root.RequestCode,
                    root.RequestedDeliveryAt,
                    dates?.CustomerFinishedAt,
                    progress?.RootStarted == true || rootTrip?.ActualStartAt != null));
            }
        }
        return result;
    }
}
