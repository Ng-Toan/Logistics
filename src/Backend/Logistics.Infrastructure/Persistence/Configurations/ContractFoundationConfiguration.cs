using Logistics.Domain.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
namespace Logistics.Infrastructure.Persistence.Configurations;

internal sealed class CurrentContractConfiguration : IEntityTypeConfiguration<CurrentContract>
{
 public void Configure(EntityTypeBuilder<CurrentContract> b)
 {
  b.ToTable("current_contracts");
  b.HasKey(x => x.RequestId).HasName("current_contracts_pkey");
  b.Property(x => x.RequestId).HasColumnName("request_id").ValueGeneratedNever();
  b.Property(x => x.ContractId).HasColumnName("contract_id");
  b.HasIndex(x => x.ContractId).IsUnique().HasDatabaseName("uq_current_contract_id");
  b.HasOne<TransportRequest>().WithMany().HasForeignKey(x => x.RequestId).OnDelete(DeleteBehavior.Restrict).HasConstraintName("fk_current_request");
  b.HasOne<Contract>().WithMany().HasForeignKey(x => new { x.RequestId, x.ContractId }).HasPrincipalKey(x => new { x.RequestId, x.Id }).OnDelete(DeleteBehavior.Restrict).HasConstraintName("fk_current_contract");
 }
}
internal sealed class ContractSnapshotConfiguration : IEntityTypeConfiguration<ContractSnapshot>
{
 public void Configure(EntityTypeBuilder<ContractSnapshot> b)
 {
  b.ToTable("contract_snapshots", t => {
   t.HasCheckConstraint("ck_snapshot_version", "schema_version > 0");
   t.HasCheckConstraint("ck_snapshot_object", "jsonb_typeof(payload) = 'object'");
   t.HasCheckConstraint("ck_snapshot_frozen", "(frozen_at IS NULL) = (frozen_by IS NULL)");
  });
  b.HasKey(x => x.ContractId).HasName("contract_snapshots_pkey");
  b.Property(x => x.ContractId).HasColumnName("contract_id").ValueGeneratedNever();
  b.Property(x => x.SchemaVersion).HasColumnName("schema_version");
  b.Property(x => x.Payload).HasColumnName("payload").HasColumnType("jsonb").IsRequired();
  b.Property(x => x.FrozenAt).HasColumnName("frozen_at").HasColumnType("timestamptz");
  b.Property(x => x.FrozenBy).HasColumnName("frozen_by");
  b.HasOne<Account>().WithMany().HasForeignKey(x => x.FrozenBy).OnDelete(DeleteBehavior.Restrict).HasConstraintName("fk_contract_snapshots_frozen_by");
  b.HasOne<Contract>().WithMany().HasForeignKey(x => x.ContractId).OnDelete(DeleteBehavior.Restrict).HasConstraintName("fk_contract_snapshots_contract");
 }
}
internal sealed class ContractDocumentSetConfiguration : IEntityTypeConfiguration<ContractDocumentSet>
{
 public void Configure(EntityTypeBuilder<ContractDocumentSet> b)
 {
  b.ToTable("contract_document_sets", t => {
   t.HasCheckConstraint("ck_document_purpose", "purpose IN ('EXPORTED_FOR_SIGNATURE','SIGNED_EVIDENCE')");
   t.HasCheckConstraint("ck_document_frozen", "(frozen_at IS NULL) = (frozen_by IS NULL)");
  });
  b.HasKey(x => x.Id).HasName("contract_document_sets_pkey");
  b.Property(x => x.Id).HasColumnName("id").UseIdentityAlwaysColumn();
  b.Property(x => x.ContractId).HasColumnName("contract_id");
  b.Property(x => x.Purpose).HasColumnName("purpose").HasMaxLength(30).IsRequired();
  b.Property(x => x.CreatedAt).HasColumnName("created_at").HasColumnType("timestamptz");
  b.Property(x => x.CreatedBy).HasColumnName("created_by");
  b.HasOne<Account>().WithMany().HasForeignKey(x => x.CreatedBy).OnDelete(DeleteBehavior.Restrict).HasConstraintName("fk_contract_document_sets_created_by");
  b.Property(x => x.FrozenAt).HasColumnName("frozen_at").HasColumnType("timestamptz");
  b.Property(x => x.FrozenBy).HasColumnName("frozen_by");
  b.HasOne<Account>().WithMany().HasForeignKey(x => x.FrozenBy).OnDelete(DeleteBehavior.Restrict).HasConstraintName("fk_contract_document_sets_frozen_by");
  b.HasOne<Contract>().WithMany().HasForeignKey(x => x.ContractId).OnDelete(DeleteBehavior.Restrict).HasConstraintName("fk_contract_document_sets_contract");
  b.HasAlternateKey(x => new { x.Id, x.ContractId }).HasName("uq_contract_document_sets_contract");
 }
}
internal sealed class ContractDocumentFileConfiguration : IEntityTypeConfiguration<ContractDocumentFile>
{
 public void Configure(EntityTypeBuilder<ContractDocumentFile> b)
 {
  b.ToTable("contract_document_files", t => {
   t.HasCheckConstraint("ck_evidence_position", "position IS NULL OR position > 0");
   t.HasCheckConstraint("ck_file_size", "byte_length > 0");
   t.HasCheckConstraint("ck_file_hash", "sha256 ~ '^[0-9a-f]{64}$'");
   t.HasCheckConstraint("ck_file_text", "length(btrim(storage_key)) > 0 AND length(btrim(original_name)) > 0 AND length(btrim(content_type)) > 0");
  });
  b.HasKey(x => x.Id).HasName("contract_document_files_pkey");
  b.Property(x => x.Id).HasColumnName("id").UseIdentityAlwaysColumn();
  b.Property(x => x.SetId).HasColumnName("set_id");
  b.Property(x => x.ContractId).HasColumnName("contract_id");
  b.Property(x => x.StorageKey).HasColumnName("storage_key").HasMaxLength(500).IsRequired();
  b.Property(x => x.OriginalName).HasColumnName("original_name").HasMaxLength(255).IsRequired();
  b.Property(x => x.ContentType).HasColumnName("content_type").HasMaxLength(150).IsRequired();
  b.Property(x => x.Position).HasColumnName("position");
  b.HasIndex(x => new { x.SetId, x.Position }).IsUnique().HasDatabaseName("uq_document_file_position").HasFilter("position IS NOT NULL");
  b.Property(x => x.ByteLength).HasColumnName("byte_length");
  b.Property(x => x.Sha256).HasColumnName("sha256").HasMaxLength(64).IsRequired();
  b.Property(x => x.UploadedAt).HasColumnName("uploaded_at").HasColumnType("timestamptz");
  b.Property(x => x.UploadedBy).HasColumnName("uploaded_by");
  b.HasOne<Account>().WithMany().HasForeignKey(x => x.UploadedBy).OnDelete(DeleteBehavior.Restrict).HasConstraintName("fk_contract_document_files_uploaded_by");
  b.HasAlternateKey(x => new { x.Id, x.ContractId }).HasName("uq_contract_document_files_contract");
  b.HasOne<ContractDocumentSet>().WithMany().HasForeignKey(x => new { x.SetId, x.ContractId }).HasPrincipalKey(x => new { x.Id, x.ContractId }).OnDelete(DeleteBehavior.Restrict).HasConstraintName("fk_contract_document_files_set_contract");
  b.HasIndex(x => x.StorageKey).IsUnique().HasDatabaseName("uq_document_storage_key");
 }
}
internal sealed class ContractSigningRecordConfiguration : IEntityTypeConfiguration<ContractSigningRecord>
{
 public void Configure(EntityTypeBuilder<ContractSigningRecord> b)
 {
  b.ToTable("contract_signing_records", t => {
   t.HasCheckConstraint("ck_signing_times", "completed_signing_at <= recorded_at");
  });
  b.HasKey(x => x.Id).HasName("contract_signing_records_pkey");
  b.Property(x => x.Id).HasColumnName("id").UseIdentityAlwaysColumn();
  b.Property(x => x.ContractId).HasColumnName("contract_id");
  b.Property(x => x.EvidenceSetId).HasColumnName("evidence_set_id");
  b.Property(x => x.RecordedBy).HasColumnName("recorded_by");
  b.HasOne<Account>().WithMany().HasForeignKey(x => x.RecordedBy).OnDelete(DeleteBehavior.Restrict).HasConstraintName("fk_contract_signing_records_recorded_by");
  b.Property(x => x.RecordedAt).HasColumnName("recorded_at").HasColumnType("timestamptz");
  b.Property(x => x.PagesAndSignaturesConfirmed).HasColumnName("pages_and_signatures_confirmed");
  b.Property(x => x.CompletedSigningAt).HasColumnName("completed_signing_at").HasColumnType("timestamptz");
  b.HasOne<ContractDocumentSet>().WithMany().HasForeignKey(x => new { x.EvidenceSetId, x.ContractId }).HasPrincipalKey(x => new { x.Id, x.ContractId }).OnDelete(DeleteBehavior.Restrict).HasConstraintName("fk_contract_signing_records_set_contract");
  b.HasIndex(x => x.ContractId).IsUnique().HasDatabaseName("uq_signing_contract");
 }
}
internal sealed class ContractPdfExportConfiguration : IEntityTypeConfiguration<ContractPdfExport>
{
 public void Configure(EntityTypeBuilder<ContractPdfExport> b)
 {
  b.ToTable("contract_pdf_exports");
  b.HasKey(x => x.Id).HasName("contract_pdf_exports_pkey");
  b.Property(x => x.Id).HasColumnName("id").UseIdentityAlwaysColumn();
  b.Property(x => x.ContractId).HasColumnName("contract_id");
  b.Property(x => x.DocumentFileId).HasColumnName("document_file_id");
  b.Property(x => x.ExportedBy).HasColumnName("exported_by");
  b.HasOne<Account>().WithMany().HasForeignKey(x => x.ExportedBy).OnDelete(DeleteBehavior.Restrict).HasConstraintName("fk_contract_pdf_exports_exported_by");
  b.Property(x => x.ExportedAt).HasColumnName("exported_at").HasColumnType("timestamptz");
  b.HasOne<ContractDocumentFile>().WithMany().HasForeignKey(x => new { x.DocumentFileId, x.ContractId }).HasPrincipalKey(x => new { x.Id, x.ContractId }).OnDelete(DeleteBehavior.Restrict).HasConstraintName("fk_export_file_contract");
 }
}
