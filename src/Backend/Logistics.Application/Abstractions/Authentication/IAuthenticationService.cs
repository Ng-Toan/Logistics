using Logistics.Contracts.Authentication;
using Logistics.Domain.Enums;

namespace Logistics.Application.Authentication;

public interface IAuthenticationService
{
    Task<LoginResponse> LoginAsync(LoginRequest request, AccountRole requiredRole, AuthenticationRequestContext context, CancellationToken cancellationToken = default);
    Task<LoginResponse> LoginWorkspaceAsync(LoginRequest request, AuthenticationRequestContext context, CancellationToken cancellationToken = default);
    Task<LoginResponse> RefreshAsync(RefreshTokenRequest request, AuthenticationRequestContext context, CancellationToken cancellationToken = default);
    Task<LoginResponse> ChangeTemporaryPasswordAsync(long accountId, ChangePasswordRequest request, AuthenticationRequestContext context, CancellationToken cancellationToken = default);
    Task ChangePasswordAsync(long accountId, ChangePasswordRequest request, CancellationToken cancellationToken = default);
    Task LogoutAsync(long accountId, string refreshToken, CancellationToken cancellationToken = default);
    Task<CurrentUserResponse> GetCurrentUserAsync(long accountId, CancellationToken cancellationToken = default);
}

public sealed record AuthenticationRequestContext(
    string? DeviceName,
    string? IpAddress,
    string? UserAgent);
