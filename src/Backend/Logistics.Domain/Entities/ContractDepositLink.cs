namespace Logistics.Domain.Entities;

public sealed class ContractDepositLink
{
    public long ContractId { get; set; }
    public string TokenHash { get; set; } = "";
    public string ProtectedToken { get; set; } = "";
    public string ProtectedUrl { get; set; } = "";
    public DateTimeOffset CreatedAt { get; set; }
}
