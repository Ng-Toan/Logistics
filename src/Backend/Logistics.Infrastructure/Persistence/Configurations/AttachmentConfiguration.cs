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
            table.HasCheckConstraint("attachments_entity_id_check", "(entity_id > 0)");
            table.HasCheckConstraint("attachments_entity_type_check", "((entity_type)::text = ANY ((ARRAY['INCIDENT'::character varying, 'TRIP_STOP'::character varying, 'RETURN_HANDOVER'::character varying, 'TRIP_RECONCILIATION'::character varying])::text[]))");
            table.HasCheckConstraint("attachments_file_size_bytes_check", "(file_size_bytes > 0)");
        });

        builder.HasKey(e => e.Id)
            .HasName("attachments_pkey");

        builder.Property(e => e.Id)
            .HasColumnName("attachment_id")
            .UseIdentityAlwaysColumn();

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

        builder.HasIndex(e => new { e.EntityType, e.EntityId, e.FileHash }, "uq_attachment_hash_entity")
            .HasDatabaseName("uq_attachment_hash_entity")
            .IsUnique();

        builder.HasIndex(e => e.StoragePath, "uq_attachment_storage")
            .HasDatabaseName("uq_attachment_storage")
            .IsUnique();

        builder.HasIndex(e => new { e.EntityType, e.EntityId }, "ix_attachments_entity")
            .HasDatabaseName("ix_attachments_entity");

        builder.HasOne(e => e.UploadedByAccount)
            .WithMany()
            .HasForeignKey(e => e.UploadedByAccountId)
            .HasConstraintName("attachments_uploaded_by_account_id_fkey")
            .OnDelete(DeleteBehavior.Restrict);
    }
}
