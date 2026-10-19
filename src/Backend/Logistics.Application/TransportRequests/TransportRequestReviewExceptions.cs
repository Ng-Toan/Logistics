using Logistics.Contracts.TransportRequests;

namespace Logistics.Application.TransportRequests;

public sealed class RequestReviewAcknowledgmentException(IReadOnlyList<TransportRequestReviewWarning> warnings)
    : Exception("Có cảnh báo ngoài vùng phục vụ. Vui lòng kiểm tra và xác nhận trước khi duyệt.")
{
    public IReadOnlyList<TransportRequestReviewWarning> Warnings { get; } = warnings;
}

public sealed class RequestReviewStorageException(bool outcomeUnknown)
    : Exception(outcomeUnknown
        ? "Mất kết nối khi xác nhận giao dịch. Chưa rõ kết quả; hãy làm mới trước khi thao tác tiếp."
        : "Chưa thể kết nối dữ liệu. Thao tác chưa được xác nhận; hãy tải lại trước khi thử tiếp.")
{
    public bool OutcomeUnknown { get; } = outcomeUnknown;
}
