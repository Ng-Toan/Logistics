using Logistics.Domain.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
namespace Logistics.Infrastructure.Persistence.Configurations;

internal sealed class ContractEmailJobConfiguration : IEntityTypeConfiguration<ContractEmailJob>
{
 public void Configure(EntityTypeBuilder<ContractEmailJob> b)
 {
  b.ToTable("contract_email_jobs"); b.HasKey(x=>x.Id).HasName("contract_email_jobs_pkey");
  b.Property(x=>x.Id).HasColumnName("id").UseIdentityAlwaysColumn();
  b.Property(x=>x.ContractId).HasColumnName("contract_id");
  b.HasIndex(x=>x.ContractId).IsUnique().HasDatabaseName("uq_contract_email_contract");
  b.HasOne<Contract>().WithMany().HasForeignKey(x=>x.ContractId).OnDelete(DeleteBehavior.Restrict).HasConstraintName("fk_contract_email_contract");
  b.Property(x=>x.ProtectedPayload).HasColumnName("protected_payload").IsRequired();
  b.Property(x=>x.ProtectedLink).HasColumnName("protected_link");
  b.Property(x=>x.State).HasColumnName("state").HasMaxLength(20);
  b.Property(x=>x.AttemptCount).HasColumnName("attempt_count");
  b.Property(x=>x.CycleAttempt).HasColumnName("cycle_attempt");
  b.Property(x=>x.AvailableAt).HasColumnName("available_at");
  b.Property(x=>x.WorkerId).HasColumnName("worker_id");
  b.Property(x=>x.Generation).HasColumnName("generation");
  b.Property(x=>x.LeaseUntil).HasColumnName("lease_until");
  b.Property(x=>x.FirstSentAt).HasColumnName("first_sent_at");
  b.Property(x=>x.ErrorCode).HasColumnName("error_code").HasMaxLength(100);
  b.Property(x=>x.CreatedAt).HasColumnName("created_at");
 }
}
internal sealed class ContractEmailAttemptConfiguration : IEntityTypeConfiguration<ContractEmailAttempt>
{
 public void Configure(EntityTypeBuilder<ContractEmailAttempt> b)
 {
  b.ToTable("contract_email_attempts");b.HasKey(x=>x.Id).HasName("contract_email_attempts_pkey");
  b.Property(x=>x.Id).HasColumnName("id").UseIdentityAlwaysColumn();
  b.Property(x=>x.JobId).HasColumnName("job_id");
  b.HasOne<ContractEmailJob>().WithMany().HasForeignKey(x=>x.JobId).OnDelete(DeleteBehavior.Restrict).HasConstraintName("fk_contract_email_attempt_job");
  b.HasIndex(x=>new{x.JobId,x.Number}).IsUnique().HasDatabaseName("uq_contract_email_attempt_number");
  b.Property(x=>x.Number).HasColumnName("number"); b.Property(x=>x.WorkerId).HasColumnName("worker_id");
  b.Property(x=>x.Generation).HasColumnName("generation");b.Property(x=>x.StartedAt).HasColumnName("started_at");
  b.Property(x=>x.CompletedAt).HasColumnName("completed_at");b.Property(x=>x.TransportSuccessAt).HasColumnName("transport_success_at");
  b.Property(x=>x.Outcome).HasColumnName("outcome").HasMaxLength(20);b.Property(x=>x.ErrorCode).HasColumnName("error_code").HasMaxLength(100);
  b.Property(x=>x.TransientFailure).HasColumnName("transient_failure");
 }
}
