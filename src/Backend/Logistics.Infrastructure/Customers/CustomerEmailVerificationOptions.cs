namespace Logistics.Infrastructure.Customers;

public sealed class CustomerEmailVerificationOptions
{
    public const string SectionName = "CustomerEmailVerification";

    public int TokenLifetimeHours { get; set; }

    public string VerificationUrl { get; set; } = string.Empty;
}