namespace Logistics.Infrastructure.Contracts;

public sealed class DepositExpiryOptions
{
    public const string Section = "DepositExpiry";
    public bool Enabled { get; set; }
    public int PollSeconds { get; set; } = 300;
    public bool IsValid => PollSeconds is >= 30 and <= 3600;
}
