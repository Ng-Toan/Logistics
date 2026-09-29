using System.Net;

namespace Logistics.Domain.Entities;

public class CustomerEmailVerificationToken
{
    // 1. verification_token_id
    public long Id { get; set; }

    // 2. customer_id
    public long CustomerId { get; set; }

    // 3. email
    public string Email { get; set; } = string.Empty;

    // 4. token_hash
    public string TokenHash { get; set; } = string.Empty;

    // 5. created_at
    public DateTimeOffset CreatedAt { get; set; }

    // 6. expires_at
    public DateTimeOffset ExpiresAt { get; set; }

    // 7. used_at
    public DateTimeOffset? UsedAt { get; set; }

    // 8. invalidated_at
    public DateTimeOffset? InvalidatedAt { get; set; }

    // 9. requested_ip_address
    public IPAddress? RequestedIpAddress { get; set; }

    // 10. used_ip_address
    public IPAddress? UsedIpAddress { get; set; }

    // Navigation property
    public Customer Customer { get; set; } = null!;
}