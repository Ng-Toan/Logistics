using Logistics.Domain.Entities;
using Logistics.Domain.Enums;
using Logistics.Contracts.Quotations;
using Logistics.Application.Common.Exceptions;

namespace Logistics.Application.Contracts;

public static class ContractLifecycleRules
{
    public static void RequireDraftEdit(Contract contract)
    {
        if(contract.Status!=ContractStatus.Draft)
            throw new ConflictException("Chỉ sửa hợp đồng nháp hiện hành.");
        if(contract.InternalReviewStatus==InternalReviewStatus.PendingReview)
            throw new ConflictException("Hợp đồng đang chờ duyệt nội bộ; chưa được chỉnh sửa.");
        if(contract.InternalReviewStatus==InternalReviewStatus.Approved)
            throw new ConflictException("Hợp đồng đã duyệt nội bộ; thông tin được khóa. Xuất PDF chính thức để ký, không lưu lại nháp.");
    }
    // WPF captures minute precision. Do not invent seconds or reject a genuine
    // signing in the same displayed minute as the fixed PDF export.
    public static bool IsSigningTimeValid(DateTimeOffset completed,DateTimeOffset exported,DateTimeOffset now)
        =>completed<=now&&completed>=exported.AddTicks(-(exported.Ticks%TimeSpan.TicksPerMinute));
    public static bool CanCreateFrom(Quotation quotation, long requestId, decimal total)
        => quotation.Status == QuotationStatus.Accepted && quotation.RequestId == requestId && quotation.TotalAmount == total
            && total > 0 && QuotationMoney.IsWholeVnd(total);

    public static bool CanReplace(Contract contract) => !contract.AcceptedAt.HasValue
        && contract.Status is ContractStatus.Draft or ContractStatus.PendingConfirmation;

    public static bool CanRecordSigning(Contract contract, long? currentId)
        => currentId == contract.Id && contract.Status == ContractStatus.PendingConfirmation;

    public static IReadOnlyDictionary<string, string[]> ValidateRejection(Contract contract, long? authenticatedAdminId, string? reason)
    {
        Dictionary<string, string[]> errors = [];
        if (authenticatedAdminId is null or <= 0) errors["Actor"] = ["Cần Admin đăng nhập; không tin AdminId từ body."];
        if (contract.Status != ContractStatus.PendingConfirmation || contract.AcceptedAt.HasValue)
            errors["Status"] = ["Chỉ ghi nhận từ chối khi hợp đồng đang chờ ký, chưa ghi nhận hoàn tất ký."];
        if (string.IsNullOrWhiteSpace(reason)) errors["Reason"] = ["Bắt buộc lý do từ chối ký."];
        else if (reason.Length > 4000) errors["Reason"] = ["Lý do từ chối tối đa 4000 ký tự."];
        return errors;
    }
}
