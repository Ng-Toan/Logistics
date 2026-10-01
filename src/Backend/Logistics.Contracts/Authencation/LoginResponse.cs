namespace Logistics.Contracts.Authentication;

public sealed record LoginResponse(
    long AccountId,
    string Username,
    string Role,
    string AccessToken,
    DateTimeOffset AccessTokenExpiresAt,
    string? RefreshToken,
    DateTimeOffset? RefreshTokenExpiresAt,
    bool MustChangePassword);