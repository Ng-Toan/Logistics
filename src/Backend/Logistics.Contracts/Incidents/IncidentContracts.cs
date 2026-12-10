namespace Logistics.Contracts.Incidents;

public sealed record IncidentCreateRequest(
    long TripId,
    long? TripStopId,
    string Type,
    string Description,
    string Continuation,
    string? Injuries,
    Guid RequestId,
    bool ConfirmAdditional = false,
    decimal? Latitude = null,
    decimal? Longitude = null,
    DateTimeOffset? LocationRecordedAt = null);

public sealed record IncidentTransitionRequest(long RowVersion, string? Resolution);

public sealed record IncidentUpdateRequest(long RowVersion, string Description, Guid RequestId);

public sealed record IncidentUpdateResponse(
    long Id,
    long AuthorAccountId,
    string Description,
    DateTimeOffset CreatedAt);

public sealed record IncidentAttachmentResponse(long Id, string FileName, string ContentType, long SizeBytes);

public sealed record IncidentResponse(
    long Id,
    long TripId,
    string TripCode,
    long? DriverId,
    string? DriverName,
    long? TripStopId,
    string? StopAddress,
    long? CreatedByAccountId,
    string? CreatedByRole,
    string Type,
    string Status,
    string Description,
    string? Continuation,
    string? Injuries,
    decimal? Latitude,
    decimal? Longitude,
    DateTimeOffset? LocationRecordedAt,
    string? Resolution,
    DateTimeOffset ReportedAt,
    DateTimeOffset? ResolvedAt,
    long RowVersion,
    IReadOnlyList<IncidentUpdateResponse> Updates,
    IReadOnlyList<IncidentAttachmentResponse> Attachments);
