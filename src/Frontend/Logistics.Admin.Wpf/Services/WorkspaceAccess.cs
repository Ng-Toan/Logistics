using Logistics.Contracts.Staff;

namespace Logistics.Admin.Wpf.Services;

internal static class WorkspaceAccess
{
    public static bool IsStaff(IAuthenticationSession? session) => string.Equals(session?.Role, "Staff", StringComparison.OrdinalIgnoreCase);
    public static bool IsSupported(string? role) =>
        string.Equals(role, "Admin", StringComparison.OrdinalIgnoreCase)
        || string.Equals(role, "Staff", StringComparison.OrdinalIgnoreCase);
    public static bool CanEdit(IAuthenticationSession? session, InternalReviewInfo? review) =>
        review?.Status != "PENDING_REVIEW" && (!IsStaff(session) || review?.CreatedByAccountId == session!.AccountId && session.AccountId.HasValue);
    public static bool CanPublish(IAuthenticationSession? session, InternalReviewInfo? review) =>
        !IsStaff(session) && (session?.StaffWorkflowEnabled != true || review?.Status == "APPROVED");
    public static string ReviewLabel(InternalReviewInfo? review) => review?.Status switch
    {
        "PENDING_REVIEW" => "Chờ duyệt nội bộ",
        "APPROVED" => "Đã duyệt nội bộ",
        "RETURNED" => "Trả lại để sửa",
        _ => "Chưa gửi duyệt"
    };
}
