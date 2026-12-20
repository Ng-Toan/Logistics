using Logistics.Domain.Enums;

namespace Logistics.Application.RegularCustomers;

public static class FrameworkAgreementRules
{
    public static bool IsWithinWindow(DateTimeOffset effectiveFrom, DateTimeOffset effectiveTo, DateTimeOffset decisionNow)
        => effectiveFrom <= decisionNow && decisionNow < effectiveTo;

    public static bool IsExpired(DateTimeOffset effectiveTo, DateTimeOffset decisionNow)
        => decisionNow >= effectiveTo;

    public static bool IsCurrentlyValid(
        FrameworkAgreementStatus storedStatus,
        DateTimeOffset effectiveFrom,
        DateTimeOffset effectiveTo,
        DateTimeOffset decisionNow)
        => storedStatus == FrameworkAgreementStatus.Active
            && IsWithinWindow(effectiveFrom, effectiveTo, decisionNow);

    public static FrameworkAgreementStatus ComputeEffectiveStatus(
        FrameworkAgreementStatus storedStatus,
        DateTimeOffset effectiveTo,
        DateTimeOffset decisionNow)
    {
        if (storedStatus is FrameworkAgreementStatus.Active or FrameworkAgreementStatus.Suspended
            && IsExpired(effectiveTo, decisionNow))
        {
            return FrameworkAgreementStatus.Expired;
        }

        return storedStatus;
    }

    public static string ToApiStatus(FrameworkAgreementStatus status) => status switch
    {
        FrameworkAgreementStatus.Draft => "DRAFT",
        FrameworkAgreementStatus.Active => "ACTIVE",
        FrameworkAgreementStatus.Suspended => "SUSPENDED",
        FrameworkAgreementStatus.Expired => "EXPIRED",
        FrameworkAgreementStatus.Terminated => "TERMINATED",
        _ => throw new InvalidOperationException($"Unsupported framework agreement status: {status}.")
    };

    public static string? NormalizeReason(string? reason)
        => string.IsNullOrWhiteSpace(reason) ? null : reason.Trim();

    public static bool CanUpdate(FrameworkAgreementStatus status)
        => status is FrameworkAgreementStatus.Draft
            or FrameworkAgreementStatus.Active
            or FrameworkAgreementStatus.Suspended;

    public static bool CanActivate(FrameworkAgreementStatus status)
        => status == FrameworkAgreementStatus.Draft;

    public static bool CanSuspend(FrameworkAgreementStatus status)
        => status == FrameworkAgreementStatus.Active;

    public static bool CanResume(FrameworkAgreementStatus status)
        => status == FrameworkAgreementStatus.Suspended;

    public static bool CanTerminate(FrameworkAgreementStatus status)
        => status is FrameworkAgreementStatus.Active or FrameworkAgreementStatus.Suspended;

    public static bool CanMarkExpired(FrameworkAgreementStatus status, DateTimeOffset effectiveTo, DateTimeOffset decisionNow)
        => status is FrameworkAgreementStatus.Active or FrameworkAgreementStatus.Suspended
            && IsExpired(effectiveTo, decisionNow);
}
