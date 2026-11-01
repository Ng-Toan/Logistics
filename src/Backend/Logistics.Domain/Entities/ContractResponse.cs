using System.Net;
using Logistics.Domain.Enums;

namespace Logistics.Domain.Entities;

public class ContractResponse
{
    public long Id { get; set; }
    public long? RecordedBy { get; set; }
    public long ContractId { get; set; }
    public CustomerResponseType ResponseType { get; set; }
    public string? CustomerComment { get; set; }
    public string RespondedEmail { get; set; } = string.Empty;
    public DateTimeOffset RespondedAt { get; set; }
    public IPAddress? IpAddress { get; set; }

    public Contract Contract { get; set; } = null!;
}
