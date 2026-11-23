using System.ComponentModel.DataAnnotations;

namespace Logistics.Contracts.Staff;

public sealed record InternalReviewVersionRequest
{
    [System.Text.Json.Serialization.JsonRequired]
    [Range(typeof(long), "0", "9223372036854775807")]
    public long RowVersion { get; init; }
}

public sealed record ReturnInternalReviewRequest
{
    [System.Text.Json.Serialization.JsonRequired]
    [Range(typeof(long), "0", "9223372036854775807")]
    public long RowVersion { get; init; }

    [Required, StringLength(4000)]
    public string Reason { get; init; } = "";
}

public sealed record InternalReviewInfo(string Status, long? CreatedByAccountId,
    long? SubmittedBy, DateTimeOffset? SubmittedAt, long? DecidedBy, DateTimeOffset? DecidedAt,
    string? ReturnReason, bool LegacyRelease);
