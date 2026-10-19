using Logistics.Domain.Entities;

namespace Logistics.Infrastructure.TransportRequests;

internal static class TransportRequestActiveQueries
{
    // Local opt-in query rule: historical navigations and audit remain unfiltered.
    public static IQueryable<TransportRequest> Active(this IQueryable<TransportRequest> source)
        => source.Where(r => r.DeletedAt == null);
}
