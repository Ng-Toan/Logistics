using System.ComponentModel.DataAnnotations;

namespace Logistics.Contracts.Authentication;

public sealed class RefreshTokenRequest
{
    [Required]
    public string RefreshToken { get; init; } = string.Empty;

    public string? DeviceName { get; init; }
}