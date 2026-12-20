using System.ComponentModel.DataAnnotations;

namespace Logistics.Contracts.TransportRequests;

public abstract class TransportRequestVersionRequest
{
    [Required(ErrorMessage = "Thiếu phiên bản yêu cầu.")]
    [Range(typeof(long), "0", "9223372036854775807")]
    public long? RowVersion { get; init; }
}

public sealed class ApproveTransportRequestRequest : TransportRequestVersionRequest
{
    public bool AcknowledgeOutsideWarning { get; init; }
    public string? RoutePricingReceipt { get; init; }
}

public sealed class RejectTransportRequestRequest : TransportRequestVersionRequest
{
    [Required(ErrorMessage = "Vui lòng nhập lý do từ chối.")]
    [StringLength(500, MinimumLength = 5, ErrorMessage = "Lý do từ chối phải từ 5 đến 500 ký tự.")]
    [RegularExpression(@"[\s\S]*\p{L}[\s\S]*", ErrorMessage = "Lý do từ chối phải có ít nhất một chữ cái.")]
    public string Reason { get; init => field = value?.Trim() ?? string.Empty; } = string.Empty;
}

public sealed class DeleteTransportRequestDraftRequest : TransportRequestVersionRequest;

public sealed record TransportRequestSoftDeleteResponse(long Id, string RequestCode,
    DateTimeOffset DeletedAt, long RowVersion);

public sealed record TransportRequestReviewWarning(string Code, string Message,
    IReadOnlyList<long> StopIds);
