using Logistics.Domain.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Logistics.Infrastructure.Persistence.Configurations;

internal sealed class QuotationEmailOutboxConfiguration : IEntityTypeConfiguration<QuotationEmailOutbox>
{
    public void Configure(EntityTypeBuilder<QuotationEmailOutbox> b)
    {
        b.ToTable("quotation_email_outbox", t =>
        {
            t.HasCheckConstraint("ck_quote_email_kind", "kind IN ('INITIAL','RESEND')");
            t.HasCheckConstraint("ck_quote_email_state", "state IN ('PENDING','PROCESSING','SENT','FAILED','UNKNOWN','CANCELLED')");
            t.HasCheckConstraint("ck_quote_email_payload", "length(protected_payload)>0");
            t.HasCheckConstraint("ck_quote_email_payload_version", "payload_version>0");
            t.HasCheckConstraint("ck_quote_email_attempt_count", "attempt_count>=0");
            t.HasCheckConstraint("ck_quote_email_generation", "claim_generation>=0");
            t.HasCheckConstraint("ck_quote_email_lease", "(state='PROCESSING' AND claimed_by IS NOT NULL AND lease_until IS NOT NULL AND completed_at IS NULL) OR (state='PENDING' AND claimed_by IS NULL AND lease_until IS NULL AND completed_at IS NULL) OR (state IN ('SENT','FAILED','UNKNOWN','CANCELLED') AND claimed_by IS NULL AND lease_until IS NULL AND completed_at IS NOT NULL AND completed_at>=created_at)");
        });
        b.HasKey(x => x.Id).HasName("quotation_email_outbox_pkey");
        b.Property(x => x.Id).HasColumnName("outbox_id").UseIdentityAlwaysColumn();
        b.Property(x => x.QuotationId).HasColumnName("quotation_id");
        b.Property(x => x.TokenId).HasColumnName("token_id");
        b.Property(x => x.EmailDeliveryLogId).HasColumnName("email_delivery_log_id");
        b.Property(x => x.CommandId).HasColumnName("command_id");
        b.Property(x => x.Kind).HasColumnName("kind").HasMaxLength(10);
        b.Property(x => x.State).HasColumnName("state").HasMaxLength(12);
        b.Property(x => x.ProtectedPayload).HasColumnName("protected_payload").HasColumnType("text");
        b.Property(x => x.PayloadVersion).HasColumnName("payload_version");
        b.Property(x => x.AttemptCount).HasColumnName("attempt_count");
        b.Property(x => x.ClaimGeneration).HasColumnName("claim_generation");
        b.Property(x => x.ClaimedBy).HasColumnName("claimed_by");
        b.Property(x => x.LeaseUntil).HasColumnName("lease_until");
        b.Property(x => x.CreatedAt).HasColumnName("created_at");
        b.Property(x => x.AvailableAt).HasColumnName("available_at");
        b.Property(x => x.CompletedAt).HasColumnName("completed_at");
        b.Property(x => x.ErrorCode).HasColumnName("error_code").HasMaxLength(80);
        b.HasOne<Quotation>().WithMany().HasForeignKey(x => x.QuotationId).HasConstraintName("quotation_email_outbox_quotation_id_fkey").OnDelete(DeleteBehavior.Restrict);
        b.HasOne<EmailActionToken>().WithMany().HasForeignKey(x => x.TokenId).HasConstraintName("quotation_email_outbox_token_id_fkey").OnDelete(DeleteBehavior.Restrict);
        b.HasOne<EmailDeliveryLog>().WithMany().HasForeignKey(x => x.EmailDeliveryLogId).HasConstraintName("quotation_email_outbox_email_delivery_log_id_fkey").OnDelete(DeleteBehavior.Restrict);
        b.HasOne<IdempotencyRequest>().WithMany().HasForeignKey(x => x.CommandId).HasConstraintName("quotation_email_outbox_command_id_fkey").OnDelete(DeleteBehavior.Restrict);
        b.HasIndex(x => x.CommandId).HasDatabaseName("quotation_email_outbox_command_id_key").IsUnique();
        b.HasIndex(x => x.QuotationId, "uq_quote_email_initial").IsUnique().HasFilter("kind = 'INITIAL'");
        b.HasIndex(x => x.QuotationId, "uq_quote_email_active").IsUnique().HasFilter("state IN ('PENDING','PROCESSING')");
        b.HasIndex(x => new { x.State, x.AvailableAt }).HasDatabaseName("ix_quote_email_ready");
        b.HasIndex(x => new { x.QuotationId, x.CreatedAt }).HasDatabaseName("ix_quote_email_history");
    }
}

internal sealed class QuotationEmailAttemptConfiguration : IEntityTypeConfiguration<QuotationEmailAttempt>
{
    public void Configure(EntityTypeBuilder<QuotationEmailAttempt> b)
    {
        b.ToTable("quotation_email_attempts", t =>
        {
            t.HasCheckConstraint("ck_quote_attempt_number", "attempt_number>0");
            t.HasCheckConstraint("ck_quote_attempt_generation", "claim_generation>0");
            t.HasCheckConstraint("ck_quote_attempt_outcome", "outcome IN ('PROCESSING','SENT','FAILED','UNKNOWN')");
            t.HasCheckConstraint("ck_quote_attempt_time", "(outcome='PROCESSING' AND completed_at IS NULL) OR (outcome<>'PROCESSING' AND completed_at IS NOT NULL AND completed_at>=started_at)");
        });
        b.HasKey(x => x.Id).HasName("quotation_email_attempts_pkey");
        b.Property(x => x.Id).HasColumnName("attempt_id").UseIdentityAlwaysColumn();
        b.Property(x => x.OutboxId).HasColumnName("outbox_id");
        b.Property(x => x.AttemptNumber).HasColumnName("attempt_number");
        b.Property(x => x.WorkerId).HasColumnName("worker_id");
        b.Property(x => x.ClaimGeneration).HasColumnName("claim_generation");
        b.Property(x => x.StartedAt).HasColumnName("started_at");
        b.Property(x => x.CompletedAt).HasColumnName("completed_at");
        b.Property(x => x.Outcome).HasColumnName("outcome").HasMaxLength(12);
        b.Property(x => x.ErrorCode).HasColumnName("error_code").HasMaxLength(80);
        b.HasOne<QuotationEmailOutbox>().WithMany().HasForeignKey(x => x.OutboxId).HasConstraintName("quotation_email_attempts_outbox_id_fkey").OnDelete(DeleteBehavior.Restrict);
        b.HasIndex(x => new { x.OutboxId, x.AttemptNumber }).HasDatabaseName("quotation_email_attempts_outbox_id_attempt_number_key").IsUnique();
    }
}
