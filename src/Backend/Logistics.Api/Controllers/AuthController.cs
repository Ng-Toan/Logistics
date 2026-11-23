using System.IdentityModel.Tokens.Jwt;
using System.Security.Claims;
using Logistics.Application.Authentication;
using Logistics.Contracts.Authentication;
using Logistics.Domain.Enums;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace Logistics.Api.Controllers;

[ApiController]
[Route("api/auth")]
public sealed class AuthController(IAuthenticationService authenticationService) : ControllerBase
{
    [AllowAnonymous]
    [HttpPost("workspace/login")]
    public Task<LoginResponse> WorkspaceLogin(LoginRequest request, CancellationToken cancellationToken) =>
        authenticationService.LoginWorkspaceAsync(request, CreateRequestContext(request.DeviceName), cancellationToken);

    [AllowAnonymous]
    [HttpPost("admin/login")]
    public Task<LoginResponse> AdminLogin(LoginRequest request, CancellationToken cancellationToken) =>
        authenticationService.LoginAsync(request, AccountRole.Admin, CreateRequestContext(request.DeviceName), cancellationToken);

    [AllowAnonymous]
    [HttpPost("driver/login")]
    public Task<LoginResponse> DriverLogin(LoginRequest request, CancellationToken cancellationToken) =>
        authenticationService.LoginAsync(request, AccountRole.Driver, CreateRequestContext(request.DeviceName), cancellationToken);

    [AllowAnonymous]
    [HttpPost("staff/login")]
    public Task<LoginResponse> StaffLogin(LoginRequest request, CancellationToken cancellationToken) =>
        authenticationService.LoginAsync(request, AccountRole.Staff, CreateRequestContext(request.DeviceName), cancellationToken);

    [AllowAnonymous]
    [HttpPost("refresh")]
    public Task<LoginResponse> Refresh(RefreshTokenRequest request, CancellationToken cancellationToken) =>
        authenticationService.RefreshAsync(request, CreateRequestContext(request.DeviceName), cancellationToken);

    [Authorize(Policy = AuthorizationPolicies.PasswordChangeOnly)]
    [HttpPost("change-temporary-password")]
    public Task<LoginResponse> ChangeTemporaryPassword(ChangePasswordRequest request, CancellationToken cancellationToken) =>
        authenticationService.ChangeTemporaryPasswordAsync(GetAccountId(), request, CreateRequestContext(null), cancellationToken);

    [Authorize(Policy = AuthorizationPolicies.AccessTokenOnly)]
    [HttpPost("change-password")]
    public async Task<IActionResult> ChangePassword(ChangePasswordRequest request, CancellationToken cancellationToken)
    {
        await authenticationService.ChangePasswordAsync(GetAccountId(), request, cancellationToken);
        return NoContent();
    }

    [Authorize(Policy = AuthorizationPolicies.AccessTokenOnly)]
    [HttpPost("logout")]
    public async Task<IActionResult> Logout(RefreshTokenRequest request, CancellationToken cancellationToken)
    {
        await authenticationService.LogoutAsync(GetAccountId(), request.RefreshToken, cancellationToken);
        return NoContent();
    }

    [Authorize(Policy = AuthorizationPolicies.AccessTokenOnly)]
    [HttpGet("me")]
    public async Task<CurrentUserResponse> Me(
        [FromServices] Microsoft.Extensions.Options.IOptions<Logistics.Application.Staff.StaffWorkflowOptions> workflow,
        CancellationToken cancellationToken)
    {
        var user = await authenticationService.GetCurrentUserAsync(GetAccountId(), cancellationToken);
        return user with { StaffWorkflowEnabled = workflow.Value.Enabled };
    }

    private long GetAccountId()
    {
        var value = User.FindFirstValue(ClaimTypes.NameIdentifier)
            ?? User.FindFirstValue(JwtRegisteredClaimNames.Sub);
        return long.TryParse(value, out var accountId)
            ? accountId
            : throw new UnauthorizedAccessException("Access token không chứa định danh tài khoản hợp lệ.");
    }

    private AuthenticationRequestContext CreateRequestContext(string? deviceName) => new(
        deviceName,
        HttpContext.Connection.RemoteIpAddress?.ToString(),
        Request.Headers.UserAgent.ToString());
}
