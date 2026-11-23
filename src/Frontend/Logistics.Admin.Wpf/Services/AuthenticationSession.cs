using Logistics.Contracts.Authentication;

namespace Logistics.Admin.Wpf.Services;

internal sealed class AuthenticationSession : IAuthenticationSession
{
    public bool StaffWorkflowEnabled { get; private set; }
    public event EventHandler? StaffSessionEnded;
    public long? AccountId { get; private set; }
    public string? Username { get; private set; }
    public string? Role { get; private set; }
    public string? AccessToken { get; private set; }
    public DateTimeOffset? AccessTokenExpiresAt { get; private set; }
    public string? RefreshToken { get; private set; }
    public DateTimeOffset? RefreshTokenExpiresAt { get; private set; }
    public bool IsAuthenticated => !string.IsNullOrWhiteSpace(AccessToken);

    public void Set(LoginResponse response)
    {
        AccountId = response.AccountId;
        Username = response.Username;
        Role = response.Role;
        AccessToken = response.AccessToken;
        AccessTokenExpiresAt = response.AccessTokenExpiresAt;
        RefreshToken = response.RefreshToken;
        RefreshTokenExpiresAt = response.RefreshTokenExpiresAt;
    }

    public void Update(CurrentUserResponse user)
    {
        AccountId = user.AccountId;
        Username = user.Username;
        Role = user.Role;
        StaffWorkflowEnabled = user.StaffWorkflowEnabled;
    }

    public void Clear()
    {
        var staff = string.Equals(Role, "Staff", StringComparison.OrdinalIgnoreCase);
        StaffWorkflowEnabled = false;
        AccountId = null;
        Username = null;
        Role = null;
        AccessToken = null;
        AccessTokenExpiresAt = null;
        RefreshToken = null;
        RefreshTokenExpiresAt = null;
        if (staff) StaffSessionEnded?.Invoke(this, EventArgs.Empty);
    }
}
