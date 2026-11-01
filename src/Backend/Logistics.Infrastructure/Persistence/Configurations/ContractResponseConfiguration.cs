using Logistics.Domain.Entities;
using Logistics.Domain.Enums;
using Logistics.Infrastructure.Persistence.Converters;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Logistics.Infrastructure.Persistence.Configurations;

internal sealed class ContractResponseConfiguration : IEntityTypeConfiguration<ContractResponse>
{
    public void Configure(EntityTypeBuilder<ContractResponse> builder)
    {
        builder.ToTable("contract_responses", table =>
        {
            table.HasCheckConstraint("ck_contract_response_comment", "(((response_type)::text = 'ACCEPTED'::text) OR (length(TRIM(BOTH FROM customer_comment)) > 0))");
            table.HasCheckConstraint("contract_responses_response_type_check", "((response_type)::text = ANY ((ARRAY['ACCEPTED'::character varying, 'REJECTED'::character varying, 'REVISION_REQUESTED'::character varying])::text[]))");
        });

        builder.HasKey(e => e.Id)
            .HasName("contract_responses_pkey");

        builder.Property(e => e.Id)
            .HasColumnName("contract_response_id")
            .UseIdentityAlwaysColumn();

        builder.Property(e => e.ContractId)
            .HasColumnName("contract_id");

        builder.Property(e => e.ResponseType)
            .HasColumnName("response_type")
            .HasMaxLength(30)
            .HasConversion(new UpperSnakeCaseEnumConverter<CustomerResponseType>());

        builder.Property(e => e.CustomerComment)
            .HasColumnName("customer_comment")
            .HasColumnType("text");

        builder.Property(e => e.RespondedEmail)
            .HasColumnName("responded_email")
            .HasMaxLength(255)
            .IsRequired();

        builder.Property(e => e.RespondedAt)
            .HasColumnName("responded_at")
            .HasColumnType("timestamptz")
            .HasDefaultValueSql("CURRENT_TIMESTAMP");

        builder.Property(e => e.IpAddress)
            .HasColumnName("ip_address")
            .HasColumnType("inet");

        builder.Property(e => e.RecordedBy).HasColumnName("recorded_by");
        builder.HasOne<Account>().WithMany().HasForeignKey(e => e.RecordedBy)
            .OnDelete(DeleteBehavior.Restrict).HasConstraintName("fk_contract_response_recorded_by");
        builder.HasIndex(e => e.ContractId, "contract_responses_contract_id_key")
            .HasDatabaseName("contract_responses_contract_id_key")
            .IsUnique();

        builder.HasOne(e => e.Contract)
            .WithOne()
            .HasForeignKey<ContractResponse>(e => e.ContractId)
            .HasConstraintName("contract_responses_contract_id_fkey")
            .OnDelete(DeleteBehavior.Restrict);
    }
}
