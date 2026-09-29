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
            table.HasCheckConstraint("ck_contract_responses_response_type_1", "response_type IN ('ACCEPTED','REJECTED','REVISION_REQUESTED')");
            table.HasCheckConstraint("ck_contract_response_comment", "response_type = 'ACCEPTED' OR length(trim(customer_comment)) > 0");
        });

        builder.HasKey(e => e.Id)
            .HasName("contract_responses_pkey");

        builder.Property(e => e.Id)
            .HasColumnName("contract_response_id")
            .ValueGeneratedOnAdd();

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

        builder.HasIndex(e => e.ContractId)
            .HasDatabaseName("ux_contract_responses_contract_id")
            .IsUnique();

        builder.HasOne(e => e.Contract)
            .WithOne()
            .HasForeignKey<ContractResponse>(e => e.ContractId)
            .OnDelete(DeleteBehavior.Restrict);
    }
}
