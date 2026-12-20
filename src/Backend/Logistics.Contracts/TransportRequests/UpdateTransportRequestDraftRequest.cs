using System.ComponentModel.DataAnnotations;

namespace Logistics.Contracts.TransportRequests;

public sealed class UpdateTransportRequestDraftRequest
    : TransportRequestDraftInput
{
    [Required(ErrorMessage = "Thiếu phiên bản cập nhật.")]
    [Range(
        typeof(long),
        "0",
        "9223372036854775807",
        ErrorMessage = "Phiên bản cập nhật không hợp lệ.")]
    public long? RowVersion { get; init; }

    public bool? UseFrameworkAgreement { get; init; }
}