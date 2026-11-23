using Logistics.Contracts.Authentication;

namespace Logistics.Admin.Wpf.Services;

public interface IAuthenticationSession
{
    long? AccountId { get; }
    string? Username { get; }
    string? Role { get; }
    string? AccessToken { get; }
    DateTimeOffset? AccessTokenExpiresAt { get; }
    string? RefreshToken { get; }
    DateTimeOffset? RefreshTokenExpiresAt { get; }
    bool IsAuthenticated { get; }
    bool StaffWorkflowEnabled => false;
    bool IsStaff => string.Equals(Role, "Staff", StringComparison.OrdinalIgnoreCase);
    void Set(LoginResponse response);
    void Update(CurrentUserResponse user);
    void Clear();
}
