using System.Text.Json;
using Logistics.Domain.Enums;

namespace Logistics.Domain.Entities;

public class ImportRow
{
    public long Id { get; set; }
    public long ImportBatchId { get; set; }
    public int RowNumber { get; set; }
    public JsonDocument RawData { get; set; } = null!;
    public JsonDocument? NormalizedData { get; set; }
    public ImportRowValidationStatus ValidationStatus { get; set; }
    public string? ErrorMessage { get; set; }
    public long? CreatedRequestId { get; set; }
    public DateTimeOffset CreatedAt { get; set; }

    public ImportBatch ImportBatch { get; set; } = null!;
    public TransportRequest? CreatedRequest { get; set; }
}
