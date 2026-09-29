using Logistics.Domain.Entities;
using Logistics.Domain.Enums;
using Logistics.Infrastructure.Persistence.Converters;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Logistics.Infrastructure.Persistence.Configurations;

internal sealed class ImportBatchConfiguration : IEntityTypeConfiguration<ImportBatch>
{
    public void Configure(EntityTypeBuilder<ImportBatch> builder)
    {
        builder.ToTable("import_batches", table =>
        {
            table.HasCheckConstraint("ck_import_batches_mapping_configuration_1", "jsonb_typeof(mapping_configuration) = 'object'");
            table.HasCheckConstraint("ck_import_batches_status_2", "status IN ('UPLOADED','VALIDATED','IMPORTED','FAILED','CANCELLED')");
            table.HasCheckConstraint("ck_import_batches_total_rows_3", "total_rows >= 0");
            table.HasCheckConstraint("ck_import_batches_valid_rows_4", "valid_rows >= 0");
            table.HasCheckConstraint("ck_import_batches_invalid_rows_5", "invalid_rows >= 0");
            table.HasCheckConstraint("ck_import_counts", "valid_rows + invalid_rows <= total_rows");
        });

        builder.HasKey(e => e.Id)
            .HasName("import_batches_pkey");

        builder.Property(e => e.Id)
            .HasColumnName("import_batch_id")
            .ValueGeneratedOnAdd();

        builder.Property(e => e.FileName)
            .HasColumnName("file_name")
            .HasMaxLength(255)
            .IsRequired();

        builder.Property(e => e.FileHash)
            .HasColumnName("file_hash")
            .HasMaxLength(128)
            .IsRequired();

        builder.Property(e => e.MappingConfiguration)
            .HasColumnName("mapping_configuration")
            .HasColumnType("jsonb")
            .IsRequired();

        builder.Property(e => e.Status)
            .HasColumnName("status")
            .HasMaxLength(20)
            .HasConversion(new UpperSnakeCaseEnumConverter<ImportBatchStatus>())
            .HasSentinel((ImportBatchStatus)0)
            .HasDefaultValueSql("'UPLOADED'");

        builder.Property(e => e.TotalRows)
            .HasColumnName("total_rows")
            .HasDefaultValueSql("0");

        builder.Property(e => e.ValidRows)
            .HasColumnName("valid_rows")
            .HasDefaultValueSql("0");

        builder.Property(e => e.InvalidRows)
            .HasColumnName("invalid_rows")
            .HasDefaultValueSql("0");

        builder.Property(e => e.CreatedAt)
            .HasColumnName("created_at")
            .HasColumnType("timestamptz")
            .HasDefaultValueSql("CURRENT_TIMESTAMP");

        builder.Property(e => e.CompletedAt)
            .HasColumnName("completed_at")
            .HasColumnType("timestamptz");

        builder.HasIndex(e => e.FileHash)
            .HasDatabaseName("ux_import_file_hash")
            .IsUnique()
            .HasFilter("status = 'IMPORTED'");
    }
}
