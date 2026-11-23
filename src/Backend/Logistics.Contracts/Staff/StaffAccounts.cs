using System.ComponentModel.DataAnnotations;

namespace Logistics.Contracts.Staff;

public sealed record CreateStaffRequest(
    [Required, StringLength(100, MinimumLength = 3)] string Username,
    [Required, StringLength(128, MinimumLength = 12)] string TemporaryPassword);

public sealed record StaffAccountChangeRequest([Required, StringLength(4000)] string Reason);

public sealed record StaffAccountResponse(long AccountId, string Username, string Status,
    bool MustChangePassword, DateTimeOffset? TemporaryPasswordExpiresAt, long RowVersion);

public sealed record StaffAccountUnlockResponse(StaffAccountResponse Account, string TemporaryPassword);
