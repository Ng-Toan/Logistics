using System.Net;
using Logistics.Application.Authentication;
using Logistics.Application.Authentication.Abstractions;
using Logistics.Application.Authentication.Models;
using Logistics.Application.Common.Exceptions;
using Logistics.Contracts.Authentication;
using Logistics.Domain.Entities;
using Logistics.Domain.Enums;
using Logistics.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace Logistics.Infrastructure.Authentication;

internal sealed class AuthenticationService : IAuthenticationService
{
    private const string InvalidCredentialsMessage = "Tên đăng nhập hoặc mật khẩu không đúng.";
    private readonly LogisticsDbContext _dbContext;
    private readonly IJwtTokenService _jwtTokenService;
    private readonly IPasswordHasher _passwordHasher;
    private readonly IRefreshTokenGenerator _refreshTokenGenerator;
    private readonly JwtOptions _options;
    private readonly TimeProvider _timeProvider;

    public AuthenticationService(
        LogisticsDbContext dbContext,
        IJwtTokenService jwtTokenService,
        IPasswordHasher passwordHasher,
        IRefreshTokenGenerator refreshTokenGenerator,
        IOptions<JwtOptions> options,
        TimeProvider timeProvider)
    {
        _dbContext = dbContext;
        _jwtTokenService = jwtTokenService;
        _passwordHasher = passwordHasher;
        _refreshTokenGenerator = refreshTokenGenerator;
        _options = options.Value;
        _timeProvider = timeProvider;
    }

    public async Task<LoginResponse> LoginAsync(LoginRequest request, AccountRole requiredRole, AuthenticationRequestContext context, CancellationToken cancellationToken = default)
    {
        var normalizedUsername = request.Username.Trim().ToLowerInvariant();
        var account = await _dbContext.Accounts.SingleOrDefaultAsync(
            candidate => candidate.Role == requiredRole && candidate.Username.ToLower() == normalizedUsername,
            cancellationToken);

        if (account is null)
        {
            throw new UnauthorizedAccessException(InvalidCredentialsMessage);
        }

        var now = _timeProvider.GetUtcNow();
        EnsureAccountCanAuthenticate(account, now);

        var verification = _passwordHasher.VerifyPassword(account, account.PasswordHash, request.Password);
        if (verification == PasswordVerificationOutcome.Failed)
        {
            account.FailedLoginCount++;
            account.UpdatedAt = now;
            if (account.FailedLoginCount >= _options.MaxFailedLoginAttempts)
            {
                account.LockoutEndAt = now.AddMinutes(_options.LockoutMinutes);
            }

            await _dbContext.SaveChangesAsync(cancellationToken);
            throw new UnauthorizedAccessException(InvalidCredentialsMessage);
        }

        if (account.MustChangePassword && account.TemporaryPasswordExpiresAt <= now)
        {
            throw new ForbiddenException("Mật khẩu tạm thời đã hết hạn. Vui lòng liên hệ quản trị viên.");
        }

        if (verification == PasswordVerificationOutcome.SuccessRehashNeeded)
        {
            account.PasswordHash = _passwordHasher.HashPassword(account, request.Password);
        }

        account.FailedLoginCount = 0;
        account.LockoutEndAt = null;
        account.LastLoginAt = now;
        account.UpdatedAt = now;

        var response = account.MustChangePassword
            ? CreatePasswordChangeResponse(account)
            : CreateSession(account, context, now);

        await _dbContext.SaveChangesAsync(cancellationToken);
        return response;
    }

    public async Task<LoginResponse> RefreshAsync(RefreshTokenRequest request, AuthenticationRequestContext context, CancellationToken cancellationToken = default)
    {
        var now = _timeProvider.GetUtcNow();
        var tokenHash = _refreshTokenGenerator.ComputeHash(request.RefreshToken);
        await using var transaction = await _dbContext.Database.BeginTransactionAsync(cancellationToken);
        var currentToken = await _dbContext.RefreshTokens
            .FromSqlInterpolated($"SELECT * FROM refresh_tokens WHERE token_hash = {tokenHash} FOR UPDATE")
            .Include(token => token.Account)
            .SingleOrDefaultAsync(cancellationToken)
            ?? throw new UnauthorizedAccessException("Refresh token không hợp lệ.");

        if (currentToken.RevokedAt is not null)
        {
            await RevokeAllActiveTokensAsync(currentToken.AccountId, now, "Phát hiện refresh token đã được sử dụng lại.", cancellationToken);
            await _dbContext.SaveChangesAsync(cancellationToken);
            await transaction.CommitAsync(cancellationToken);
            throw new UnauthorizedAccessException("Refresh token không hợp lệ.");
        }

        if (currentToken.ExpiresAt <= now)
        {
            throw new UnauthorizedAccessException("Refresh token đã hết hạn.");
        }

        EnsureAccountCanAuthenticate(currentToken.Account, now);
        if (currentToken.Account.MustChangePassword)
        {
            throw new ForbiddenException("Tài khoản phải đổi mật khẩu trước khi tạo phiên đăng nhập.");
        }

        var response = CreateSession(currentToken.Account, context with { DeviceName = request.DeviceName ?? context.DeviceName }, now);
        var replacement = _dbContext.RefreshTokens.Local.Single(token => token.TokenHash == _refreshTokenGenerator.ComputeHash(response.RefreshToken!));
        await _dbContext.SaveChangesAsync(cancellationToken);

        currentToken.RevokedAt = now;
        currentToken.RevokeReason = "Đã xoay vòng refresh token.";
        currentToken.ReplacedByTokenId = replacement.Id;
        await _dbContext.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return response;
    }

    public async Task<LoginResponse> ChangeTemporaryPasswordAsync(long accountId, ChangePasswordRequest request, AuthenticationRequestContext context, CancellationToken cancellationToken = default)
    {
        var account = await FindAccountAsync(accountId, cancellationToken);
        var now = _timeProvider.GetUtcNow();
        EnsureAccountCanAuthenticate(account, now);
        if (!account.MustChangePassword)
        {
            throw new BadRequestException("Tài khoản không còn yêu cầu đổi mật khẩu tạm thời.");
        }

        ValidatePasswordChange(account, request);
        account.PasswordHash = _passwordHasher.HashPassword(account, request.NewPassword);
        account.MustChangePassword = false;
        account.TemporaryPasswordExpiresAt = null;
        account.PasswordChangedAt = now;
        account.FailedLoginCount = 0;
        account.LockoutEndAt = null;
        account.UpdatedAt = now;

        var response = CreateSession(account, context, now);
        await _dbContext.SaveChangesAsync(cancellationToken);
        return response;
    }

    public async Task ChangePasswordAsync(long accountId, ChangePasswordRequest request, CancellationToken cancellationToken = default)
    {
        var account = await FindAccountAsync(accountId, cancellationToken);
        var now = _timeProvider.GetUtcNow();
        EnsureAccountCanAuthenticate(account, now);
        if (account.MustChangePassword)
        {
            throw new ForbiddenException("Hãy sử dụng chức năng đổi mật khẩu tạm thời.");
        }

        ValidatePasswordChange(account, request);
        account.PasswordHash = _passwordHasher.HashPassword(account, request.NewPassword);
        account.PasswordChangedAt = now;
        account.UpdatedAt = now;
        await RevokeAllActiveTokensAsync(accountId, now, "Mật khẩu đã được thay đổi.", cancellationToken);
        await _dbContext.SaveChangesAsync(cancellationToken);
    }

    public async Task LogoutAsync(long accountId, string refreshToken, CancellationToken cancellationToken = default)
    {
        var tokenHash = _refreshTokenGenerator.ComputeHash(refreshToken);
        var token = await _dbContext.RefreshTokens.SingleOrDefaultAsync(
            candidate => candidate.AccountId == accountId && candidate.TokenHash == tokenHash,
            cancellationToken);
        if (token is null || token.RevokedAt is not null)
        {
            return;
        }

        token.RevokedAt = _timeProvider.GetUtcNow();
        token.RevokeReason = "Đăng xuất.";
        await _dbContext.SaveChangesAsync(cancellationToken);
    }

    public async Task<CurrentUserResponse> GetCurrentUserAsync(long accountId, CancellationToken cancellationToken = default)
    {
        var account = await FindAccountAsync(accountId, cancellationToken);
        EnsureAccountCanAuthenticate(account, _timeProvider.GetUtcNow());
        if (account.MustChangePassword)
        {
            throw new ForbiddenException("Tài khoản phải đổi mật khẩu trước.");
        }

        return new CurrentUserResponse(account.Id, account.Username, account.Role.ToString(), account.MustChangePassword);
    }

    private LoginResponse CreatePasswordChangeResponse(Account account)
    {
        var accessToken = _jwtTokenService.CreateAccessToken(account, passwordChangeOnly: true);
        return new LoginResponse(account.Id, account.Username, account.Role.ToString(), accessToken.Token, accessToken.ExpiresAt, null, null, true);
    }

    private LoginResponse CreateSession(Account account, AuthenticationRequestContext context, DateTimeOffset now)
    {
        var accessToken = _jwtTokenService.CreateAccessToken(account);
        var rawRefreshToken = _refreshTokenGenerator.GenerateToken();
        var refreshToken = new RefreshToken
        {
            AccountId = account.Id,
            TokenHash = _refreshTokenGenerator.ComputeHash(rawRefreshToken),
            CreatedAt = now,
            ExpiresAt = now.AddDays(_options.RefreshTokenDays),
            DeviceName = TrimToLength(context.DeviceName, 200),
            UserAgent = TrimToLength(context.UserAgent, 500),
            IpAddress = IPAddress.TryParse(context.IpAddress, out var ipAddress) ? ipAddress : null
        };
        _dbContext.RefreshTokens.Add(refreshToken);
        return new LoginResponse(account.Id, account.Username, account.Role.ToString(), accessToken.Token, accessToken.ExpiresAt, rawRefreshToken, refreshToken.ExpiresAt, false);
    }

    private void ValidatePasswordChange(Account account, ChangePasswordRequest request)
    {
        if (request.NewPassword != request.ConfirmNewPassword)
        {
            throw new BadRequestException("Mật khẩu mới và xác nhận mật khẩu không khớp.");
        }
        if (account.Role == AccountRole.Driver && !DriverPasswordPolicy.IsValid(request.NewPassword))
        {
            throw new BadRequestException(DriverPasswordPolicy.ErrorMessage);
        }
        if (_passwordHasher.VerifyPassword(account, account.PasswordHash, request.CurrentPassword) == PasswordVerificationOutcome.Failed)
        {
            throw new UnauthorizedAccessException("Mật khẩu hiện tại không đúng.");
        }
        if (_passwordHasher.VerifyPassword(account, account.PasswordHash, request.NewPassword) != PasswordVerificationOutcome.Failed)
        {
            throw new BadRequestException("Mật khẩu mới phải khác mật khẩu hiện tại.");
        }
    }

    private void EnsureAccountCanAuthenticate(Account account, DateTimeOffset now)
    {
        if (account.Status == AccountStatus.Locked)
            throw new ForbiddenException("Tài khoản đã bị quản trị viên khóa.");
        if (account.LockoutEndAt > now)
            throw new ForbiddenException("Tài khoản đang bị khóa tạm thời. Vui lòng thử lại sau.");
        if (account.LockoutEndAt is not null)
        {
            account.LockoutEndAt = null;
            account.FailedLoginCount = 0;
            account.UpdatedAt = now;
        }
    }

    private async Task<Account> FindAccountAsync(long accountId, CancellationToken cancellationToken) =>
        await _dbContext.Accounts.SingleOrDefaultAsync(account => account.Id == accountId, cancellationToken)
        ?? throw new UnauthorizedAccessException("Tài khoản không tồn tại.");

    private Task RevokeAllActiveTokensAsync(long accountId, DateTimeOffset now, string reason, CancellationToken cancellationToken) =>
        _dbContext.RefreshTokens
            .Where(token => token.AccountId == accountId && token.RevokedAt == null)
            .ExecuteUpdateAsync(update => update
                .SetProperty(token => token.RevokedAt, now)
                .SetProperty(token => token.RevokeReason, reason), cancellationToken);

    private static string? TrimToLength(string? value, int maxLength) =>
        string.IsNullOrWhiteSpace(value) ? null : value.Trim()[..Math.Min(value.Trim().Length, maxLength)];
}
