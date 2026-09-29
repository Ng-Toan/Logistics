using Logistics.Domain.Entities;
using Logistics.Domain.Enums;
using Logistics.Infrastructure.Persistence.Converters;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Logistics.Infrastructure.Persistence.Configurations;

internal sealed class AttachmentConfiguration : IEntityTypeConfiguration<Attachment>
{
    public void Configure(EntityTypeBuilder<Attachment> builder)
    {
        builder.ToTable("attachments", table =>
        {
            table.HasCheckConstraint("ck_attachments_entity_type_1", "entity_type IN ('INCIDENT','TRIP_STOP','RETURN_HANDOVER','TRIP_RECONCILIATION')");
            table.HasCheckConstraint("ck_attachments_entity_id_2", "entity_id > 0");
            table.HasCheckConstraint("ck_attachments_file_size_bytes_3", "file_size_bytes > 0");
        });

        builder.HasKey(e => e.Id)
            .HasName("attachments_pkey");

        builder.Property(e => e.Id)
            .HasColumnName("attachment_id")
            .ValueGeneratedOnAdd();

        builder.Property(e => e.UploadedByAccountId)
            .HasColumnName("uploaded_by_account_id");

        builder.Property(e => e.EntityType)
            .HasColumnName("entity_type")
            .HasMaxLength(30)
            .HasConversion(new UpperSnakeCaseEnumConverter<AttachmentEntityType>());

        builder.Property(e => e.EntityId)
            .HasColumnName("entity_id");

        builder.Property(e => e.FileName)
            .HasColumnName("file_name")
            .HasMaxLength(255)
            .IsRequired();

        builder.Property(e => e.StoragePath)
            .HasColumnName("storage_path")
            .HasMaxLength(1000)
            .IsRequired();

        builder.Property(e => e.ContentType)
            .HasColumnName("content_type")
            .HasMaxLength(100)
            .IsRequired();

        builder.Property(e => e.FileSizeBytes)
            .HasColumnName("file_size_bytes");

        builder.Property(e => e.FileHash)
            .HasColumnName("file_hash")
            .HasMaxLength(128)
            .IsRequired();

        builder.Property(e => e.CreatedAt)
            .HasColumnName("created_at")
            .HasColumnType("timestamptz")
            .HasDefaultValueSql("CURRENT_TIMESTAMP");

        builder.HasIndex(e => e.StoragePath)
            .HasDatabaseName("uq_attachment_storage")
            .IsUnique();

        builder.HasIndex(e => new { e.EntityType, e.EntityId, e.FileHash })
            .HasDatabaseName("uq_attachment_hash_entity")
            .IsUnique();

        builder.HasIndex(e => new { e.EntityType, e.EntityId })
            .HasDatabaseName("ix_attachments_entity");

        builder.HasOne(e => e.UploadedByAccount)
            .WithMany()
            .HasForeignKey(e => e.UploadedByAccountId)
            .OnDelete(DeleteBehavior.Restrict);
    }
}
