using Logistics.Contracts.Authentication;

namespace Logistics.Admin.Wpf.Services;

public interface IAuthenticationApiClient
{
    Task<LoginResponse> LoginStaffAsync(LoginRequest request, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    Task<LoginResponse> LoginWorkspaceAsync(LoginRequest request, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    Task<LoginResponse> LoginAdminAsync(LoginRequest request, CancellationToken cancellationToken = default);
    Task<LoginResponse> RefreshAsync(string refreshToken, string? deviceName = null, CancellationToken cancellationToken = default);
    Task<LoginResponse> ChangeTemporaryPasswordAsync(ChangePasswordRequest request, CancellationToken cancellationToken = default);
    Task ChangePasswordAsync(ChangePasswordRequest request, CancellationToken cancellationToken = default);
    Task LogoutAsync(string refreshToken, CancellationToken cancellationToken = default);
    Task<CurrentUserResponse> GetCurrentUserAsync(CancellationToken cancellationToken = default);
}
