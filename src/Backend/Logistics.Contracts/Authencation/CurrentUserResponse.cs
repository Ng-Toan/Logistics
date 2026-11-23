namespace Logistics.Contracts.Authentication;

public sealed record CurrentUserResponse(
    long AccountId,
    string Username,
    string Role,
    bool MustChangePassword)
{
    public bool StaffWorkflowEnabled { get; init; }
}