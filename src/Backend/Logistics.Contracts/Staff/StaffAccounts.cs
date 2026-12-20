using System.ComponentModel.DataAnnotations;

namespace Logistics.Contracts.Staff;

public sealed record CreateStaffRequest(
    string Username,
    string TemporaryPassword,
    StaffProfileInput? Profile = null) : IValidatableObject
{
    public IEnumerable<ValidationResult> Validate(ValidationContext validationContext)
    {
        if (StaffInputValidation.ValidateUsername(Username, out _) is { } userError)
            yield return new ValidationResult(userError, [nameof(Username)]);
        if (StaffInputValidation.ValidateTemporaryPassword(TemporaryPassword) is { } passError)
            yield return new ValidationResult(passError, [nameof(TemporaryPassword)]);
    }
}

public sealed record StaffProfileInput(
    string FullName,
    string? Phone = null,
    string? Email = null,
    string? Department = null,
    string? JobTitle = null) : IValidatableObject
{
    public IEnumerable<ValidationResult> Validate(ValidationContext validationContext)
    {
        foreach (var (field, message) in StaffInputValidation.ValidateProfile(this).Errors)
            yield return new ValidationResult(message, [field]);
    }
}

public sealed record UpdateStaffProfileRequest(long RowVersion, StaffProfileInput Profile);
public sealed record ResetStaffPasswordRequest(long RowVersion, Guid CommandId);

public sealed record StaffAccountChangeRequest([Required, StringLength(4000)] string Reason);

public sealed record StaffAccountResponse(long AccountId, string Username, string Status,
    bool MustChangePassword, DateTimeOffset? TemporaryPasswordExpiresAt, long RowVersion,
    string? StaffCode = null, string? FullName = null, string? Phone = null, string? Email = null,
    string? Department = null, string? JobTitle = null, long ProfileRowVersion = 0);

public sealed record StaffAccountUnlockResponse(StaffAccountResponse Account, string TemporaryPassword);
