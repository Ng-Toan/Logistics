using System.IdentityModel.Tokens.Jwt;
using System.Security.Claims;
using System.Text;
using Logistics.Application.Authentication;
using Logistics.Application.Authentication.Abstractions;
using Logistics.Application.Authentication.Models;
using Logistics.Domain.Entities;
using Microsoft.Extensions.Options;
using Microsoft.IdentityModel.Tokens;

namespace Logistics.Infrastructure.Authentication;

internal sealed class JwtTokenService : IJwtTokenService
{
    private readonly JwtOptions _options;
    private readonly TimeProvider _timeProvider;

    public JwtTokenService(
        IOptions<JwtOptions> options,
        TimeProvider timeProvider)
    {
        _options = options.Value;
        _timeProvider = timeProvider;
    }

    public GeneratedAccessToken CreateAccessToken(
        Account account,
        bool passwordChangeOnly = false)
    {
        var now = _timeProvider.GetUtcNow();

        var expiresAt = now.AddMinutes(
            passwordChangeOnly
                ? _options.PasswordChangeTokenMinutes
                : _options.AccessTokenMinutes);

        var claims = new List<Claim>
        {
            new(
                JwtRegisteredClaimNames.Sub,
                account.Id.ToString()),

            new(
                JwtRegisteredClaimNames.UniqueName,
                account.Username),

            new(
                ClaimTypes.NameIdentifier,
                account.Id.ToString()),

            new(
                ClaimTypes.Name,
                account.Username),

            new(
                "role",
                account.Role.ToString()),

            new(
                JwtRegisteredClaimNames.Jti,
                Guid.NewGuid().ToString()),

            new(
                "must_change_password",
                account.MustChangePassword.ToString().ToLowerInvariant()),

            new(
                "token_purpose",
                passwordChangeOnly
                    ? "password_change"
                    : "access"),

            new(
                AccountCredentialStamp.ClaimType,
                AccountCredentialStamp.Compute(account.PasswordHash, _options.SigningKey))
        };

        var signingKey = new SymmetricSecurityKey(
            Encoding.UTF8.GetBytes(_options.SigningKey));

        var signingCredentials = new SigningCredentials(
            signingKey,
            SecurityAlgorithms.HmacSha256);

        var token = new JwtSecurityToken(
            issuer: _options.Issuer,
            audience: _options.Audience,
            claims: claims,
            notBefore: now.UtcDateTime,
            expires: expiresAt.UtcDateTime,
            signingCredentials: signingCredentials);

        var tokenValue = new JwtSecurityTokenHandler()
            .WriteToken(token);

        return new GeneratedAccessToken(
            tokenValue,
            expiresAt);
    }
}
