using Logistics.Domain.Entities;
using Logistics.Domain.Enums;

namespace Logistics.Infrastructure.Trips;

// Recorded visit timestamps identify the endpoint. Planned sequence alone is never evidence of arrival.
internal static class ActualCompletionEvidence
{
    internal sealed record Basis(DateTimeOffset CompletedAt, TripStop Endpoint);

    internal static Basis? Resolve(Trip trip, long driverId, IReadOnlyList<TripAssignment> assignments,
        IReadOnlyList<TripStop> stops, IReadOnlyList<long> expectedStopIds, DateTimeOffset now)
    {
        if (trip.ActualStartAt is not { } start || trip.CompletedAt is not { } end || end < start || end > now
            || stops.Count == 0 || !stops.Select(s => s.RequestStopId).Order().SequenceEqual(expectedStopIds.Order())
            || stops.Any(s => s.Status is not (TripStopStatus.Completed or TripStopStatus.Partial or TripStopStatus.Failed)
                || s.CompletedAt is null || s.CompletedAt < start || s.CompletedAt > end)) return null;
        var hasSequence = stops.Any(s => s.ActualSequence is not null);
        if (hasSequence && (stops.Any(s => s.ActualSequence is null or <= 0)
            || stops.Select(s => s.ActualSequence).Distinct().Count() != stops.Count)) return null;
        var endpoints = stops.Where(s => hasSequence ? s.ActualSequence == stops.Max(s => s.ActualSequence)
            : s.CompletedAt == stops.Max(s => s.CompletedAt)).ToArray();
        if (endpoints.Length != 1) return null;
        var endpoint = endpoints[0];
        if (endpoint.CompletedAt != stops.Max(s => s.CompletedAt)
            || endpoint.ArrivedAt is not { } arrival || arrival < start || arrival > endpoint.CompletedAt
            || endpoint.Latitude is < -90 or > 90 || endpoint.Longitude is < -180 or > 180) return null;
        var covering = assignments.Where(a => a.StartedAt is { } began && a.AssignedAt <= began && began <= end
            && (a.EndedAt is null ? a.IsCurrent : a.EndedAt >= end)
            && (a.UnassignedAt is null || a.UnassignedAt >= end)).ToArray();
        if (covering.Length != 1 || covering[0].DriverId != driverId) return null;
        return new(end, endpoint);
    }
}
