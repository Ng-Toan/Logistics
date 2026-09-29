using System.Net;

namespace Logistics.Domain.Entities;

public class RefreshToken
{
    public long Id { get; set; }
    public long AccountId { get; set; }
    public string TokenHash { get; set; } = string.Empty;
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset ExpiresAt { get; set; }
    public DateTimeOffset? RevokedAt { get; set; }
    public string? RevokeReason { get; set; }
    public long? ReplacedByTokenId { get; set; }
    public string? DeviceName { get; set; }
    public IPAddress? IpAddress { get; set; }
    public string? UserAgent { get; set; }

    public Account Account { get; set; } = null!;
    public RefreshToken? ReplacedByToken { get; set; }
}
