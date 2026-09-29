using System.Text.Json;
using Logistics.Domain.Enums;

namespace Logistics.Domain.Entities;

public class ImportBatch
{
    public long Id { get; set; }
    public string FileName { get; set; } = string.Empty;
    public string FileHash { get; set; } = string.Empty;
    public JsonDocument MappingConfiguration { get; set; } = null!;
    public ImportBatchStatus Status { get; set; } = ImportBatchStatus.Uploaded;
    public int TotalRows { get; set; }
    public int ValidRows { get; set; }
    public int InvalidRows { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset? CompletedAt { get; set; }

}
