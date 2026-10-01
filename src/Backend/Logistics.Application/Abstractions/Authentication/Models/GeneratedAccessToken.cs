namespace Logistics.Application.Authentication.Models;

public sealed record GeneratedAccessToken(
    string Token,
    DateTimeOffset ExpiresAt);