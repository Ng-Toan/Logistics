namespace Logistics.Contracts.Customers;

public sealed record CustomerResponse(
    long Id,
    string CustomerCode,
    string CustomerName,
    string CustomerType,
    string? TaxCode,
    string Phone,
    string Email,
    DateTimeOffset? EmailVerifiedAt,
    bool IsActive,
    long RowVersion,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt,
    bool IsRegular = false)
{
    public bool IsEmailVerified => EmailVerifiedAt.HasValue;
}