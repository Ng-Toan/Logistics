using Logistics.Domain.Entities;
using Logistics.Domain.Enums;
using Logistics.Infrastructure.Persistence.Converters;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Logistics.Infrastructure.Persistence.Configurations;

internal sealed class ImportRowConfiguration : IEntityTypeConfiguration<ImportRow>
{
    public void Configure(EntityTypeBuilder<ImportRow> builder)
    {
        builder.ToTable("import_rows", table =>
        {
            table.HasCheckConstraint("ck_import_rows_row_number_1", "row_number > 0");
            table.HasCheckConstraint("ck_import_rows_validation_status_2", "validation_status IN ('PENDING','VALID','INVALID','IMPORTED')");
            table.HasCheckConstraint("ck_import_row_error", "(validation_status = 'INVALID' AND length(trim(error_message)) > 0) OR validation_status <> 'INVALID'");
            table.HasCheckConstraint("ck_import_row_request", "(validation_status = 'IMPORTED' AND created_request_id IS NOT NULL) OR validation_status <> 'IMPORTED'");
        });

        builder.HasKey(e => e.Id)
            .HasName("import_rows_pkey");

        builder.Property(e => e.Id)
            .HasColumnName("import_row_id")
            .ValueGeneratedOnAdd();

        builder.Property(e => e.ImportBatchId)
            .HasColumnName("import_batch_id");

        builder.Property(e => e.RowNumber)
            .HasColumnName("row_number");

        builder.Property(e => e.RawData)
            .HasColumnName("raw_data")
            .HasColumnType("jsonb")
            .IsRequired();

        builder.Property(e => e.NormalizedData)
            .HasColumnName("normalized_data")
            .HasColumnType("jsonb");

        builder.Property(e => e.ValidationStatus)
            .HasColumnName("validation_status")
            .HasMaxLength(20)
            .HasConversion(new UpperSnakeCaseEnumConverter<ImportRowValidationStatus>());

        builder.Property(e => e.ErrorMessage)
            .HasColumnName("error_message")
            .HasColumnType("text");

        builder.Property(e => e.CreatedRequestId)
            .HasColumnName("created_request_id");

        builder.Property(e => e.CreatedAt)
            .HasColumnName("created_at")
            .HasColumnType("timestamptz")
            .HasDefaultValueSql("CURRENT_TIMESTAMP");

        builder.HasIndex(e => new { e.ImportBatchId, e.RowNumber })
            .HasDatabaseName("uq_import_row")
            .IsUnique();

        builder.HasOne(e => e.ImportBatch)
            .WithMany()
            .HasForeignKey(e => e.ImportBatchId)
            .OnDelete(DeleteBehavior.Restrict);

        builder.HasOne(e => e.CreatedRequest)
            .WithMany()
            .HasForeignKey(e => e.CreatedRequestId)
            .OnDelete(DeleteBehavior.Restrict);
    }
}
