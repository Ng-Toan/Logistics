namespace Logistics.Contracts.Staff;

public sealed record CustomerLookupItem(
    long Id,
    string Code,
    string Name,
    bool EligibleForRequest,
    string Phone = "",
    string Email = "",
    bool IsRegular = false,
    long? ActiveFrameworkAgreementId = null,
    string? ActiveFrameworkAgreementNumber = null,
    DateTimeOffset? ActiveFrameworkAgreementEffectiveTo = null);
