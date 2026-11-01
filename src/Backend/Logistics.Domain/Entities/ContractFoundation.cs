namespace Logistics.Domain.Entities;

public sealed class CurrentContract
{
    public long RequestId { get; set; }
    public long ContractId { get; set; }
}
public sealed class ContractSnapshot
{
    public long ContractId { get; set; }
    public int SchemaVersion { get; set; }
    public System.Text.Json.JsonDocument Payload { get; set; } = null!;
    public DateTimeOffset? FrozenAt { get; set; }
    public long? FrozenBy { get; set; }
}
public sealed class ContractDocumentSet
{
    public long Id { get; set; }
    public long ContractId { get; set; }
    public string Purpose { get; set; } = string.Empty;
    public DateTimeOffset CreatedAt { get; set; }
    public long CreatedBy { get; set; }
    public DateTimeOffset? FrozenAt { get; set; }
    public long? FrozenBy { get; set; }
}
public sealed class ContractDocumentFile
{
    public int? Position { get; set; }
    public long Id { get; set; }
    public long SetId { get; set; }
    public long ContractId { get; set; }
    public string StorageKey { get; set; } = string.Empty;
    public string OriginalName { get; set; } = string.Empty;
    public string ContentType { get; set; } = string.Empty;
    public long ByteLength { get; set; }
    public string Sha256 { get; set; } = string.Empty;
    public DateTimeOffset UploadedAt { get; set; }
    public long UploadedBy { get; set; }
}
public sealed class ContractSigningRecord
{
    public bool? PagesAndSignaturesConfirmed { get; set; }
    public long Id { get; set; }
    public long ContractId { get; set; }
    public long EvidenceSetId { get; set; }
    public long RecordedBy { get; set; }
    public DateTimeOffset RecordedAt { get; set; }
    public DateTimeOffset CompletedSigningAt { get; set; }
}
public sealed class ContractPdfExport
{
    public long Id { get; set; }
    public long ContractId { get; set; }
    public long DocumentFileId { get; set; }
    public long ExportedBy { get; set; }
    public DateTimeOffset ExportedAt { get; set; }
}
