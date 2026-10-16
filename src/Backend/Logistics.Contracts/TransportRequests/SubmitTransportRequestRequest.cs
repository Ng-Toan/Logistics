using System.ComponentModel.DataAnnotations;

namespace Logistics.Contracts.TransportRequests;

public sealed class SubmitTransportRequestRequest
{
    [Required(ErrorMessage = "Thiếu phiên bản yêu cầu.")]
    [Range(
        typeof(long),
        "0",
        "9223372036854775807",
        ErrorMessage = "Phiên bản yêu cầu không hợp lệ.")]
    public long? RowVersion { get; init; }
}