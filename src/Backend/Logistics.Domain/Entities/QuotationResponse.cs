using System.Net;
using Logistics.Domain.Enums;

namespace Logistics.Domain.Entities;

public class QuotationResponse
{
    public long Id { get; set; }
    public long QuotationId { get; set; }
    public CustomerResponseType ResponseType { get; set; }
    public string? CustomerComment { get; set; }
    public string RespondedEmail { get; set; } = string.Empty;
    public DateTimeOffset RespondedAt { get; set; }
    public IPAddress? IpAddress { get; set; }

    public Quotation Quotation { get; set; } = null!;
}
