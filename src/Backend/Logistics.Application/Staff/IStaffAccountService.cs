using Logistics.Contracts.Staff;

namespace Logistics.Application.Staff;

public interface IStaffAccountService
{
    Task<IReadOnlyList<StaffAccountResponse>> ListAsync(CancellationToken ct);
    Task<StaffAccountResponse> ReadAsync(long id, CancellationToken ct);
    Task<StaffAccountResponse> CreateAsync(CreateStaffRequest input, CancellationToken ct);
    Task<StaffAccountResponse> UpdateAsync(long id, UpdateStaffProfileRequest input, CancellationToken ct);
    Task<StaffAccountUnlockResponse> ResetPasswordAsync(long id, ResetStaffPasswordRequest input, CancellationToken ct);
    Task<StaffAccountResponse> LockAsync(long id, StaffAccountChangeRequest input, CancellationToken ct);
    Task<StaffAccountUnlockResponse> UnlockAsync(long id, StaffAccountChangeRequest input, CancellationToken ct);
}
