using Logistics.Domain.Enums;

namespace Logistics.Domain.Entities;

public class Customer
{
    public long Id { get; set; }
    public long? CreatedByAccountId { get; set; }

    public string CustomerCode { get; set; } = string.Empty;

    public string CustomerName { get; set; } = string.Empty;

    public CustomerType Type { get; set; }

    public string? TaxCode { get; set; }

    public string Phone { get; set; } = string.Empty;

    public string Email { get; set; } = string.Empty;

    public DateTimeOffset? EmailVerifiedAt { get; set; }

    public bool IsActive { get; set; } = true;

    public bool IsRegular { get; set; }

    public long RowVersion { get; set; }

    public DateTimeOffset CreatedAt { get; set; }

    public DateTimeOffset UpdatedAt { get; set; }

    // Navigation properties
    public ICollection<CustomerEmailVerificationToken> EmailVerificationTokens
    { get; set; } = new List<CustomerEmailVerificationToken>();

    public ICollection<TransportRequest> TransportRequests
    { get; set; } = new List<TransportRequest>();
}