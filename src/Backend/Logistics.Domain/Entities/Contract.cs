using System.Text.Json;
using Logistics.Domain.Enums;

namespace Logistics.Domain.Entities;

public class Contract
{
    public long Id { get; set; }
    public string ContractNumber { get; set; } = string.Empty;
    public long RequestId { get; set; }
    public long QuotationId { get; set; }
    public int VersionNumber { get; set; }
    public ContractStatus Status { get; set; } = ContractStatus.Draft;
    public JsonDocument CustomerSnapshot { get; set; } = null!;
    public decimal TotalAmount { get; set; }
    public decimal DepositPercentage { get; set; }
    public decimal DepositAmount { get; set; }
    public decimal RemainingAmount { get; set; }
    public DateTimeOffset? DepositDueAt { get; set; }
    public DateTimeOffset? SentAt { get; set; }
    public DateTimeOffset? AcceptedAt { get; set; }
    public long RowVersion { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }

    public TransportRequest Request { get; set; } = null!;
    public Quotation Quotation { get; set; } = null!;
}
