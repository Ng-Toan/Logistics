using Logistics.Domain.Enums;

namespace Logistics.Domain.Entities;

public class Attachment
{
    public long Id { get; set; }
    public long? UploadedByAccountId { get; set; }
    public AttachmentEntityType EntityType { get; set; }
    public long EntityId { get; set; }
    public string FileName { get; set; } = string.Empty;
    public string StoragePath { get; set; } = string.Empty;
    public string ContentType { get; set; } = string.Empty;
    public long FileSizeBytes { get; set; }
    public string FileHash { get; set; } = string.Empty;
    public DateTimeOffset CreatedAt { get; set; }

    public Account? UploadedByAccount { get; set; }
}
