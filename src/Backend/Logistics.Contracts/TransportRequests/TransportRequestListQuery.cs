using System.ComponentModel.DataAnnotations;

namespace Logistics.Contracts.TransportRequests;

public sealed class TransportRequestListQuery
{
    [Range(1, int.MaxValue)] public int Page { get; init; } = 1;
    // Operational response cap, not a business constraint on Request contents.
    [Range(1, 100)] public int PageSize { get; init; } = 25;
    public string? Search { get; init; }
    public string? Status { get; init; }
    // Explicit view scope; null preserves the existing shared all-request API.
    public string? Scope { get; init; }
    [Range(typeof(long), "1", "9223372036854775807")]
    public long? CustomerId { get; init; }
}

public sealed record TransportRequestPageResponse(
    IReadOnlyList<TransportRequestSummaryResponse> Items,
    long TotalCount, int Page, int PageSize);
