namespace Logistics.Admin.Wpf.ViewModels;

internal static class StaffReviewFilters
{
    public static IReadOnlyList<RequestStatusOption> Options { get; } =
    [
        new("REVIEW_Returned", "Duyệt nội bộ · Bị trả lại"),
        new("REVIEW_PendingReview", "Duyệt nội bộ · Chờ duyệt"),
        new("REVIEW_Approved", "Duyệt nội bộ · Đã duyệt"),
        new("REVIEW_NotSubmitted", "Duyệt nội bộ · Chưa gửi")
    ];
}
