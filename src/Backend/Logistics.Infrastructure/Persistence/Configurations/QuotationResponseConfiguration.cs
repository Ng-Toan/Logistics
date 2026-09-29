using Logistics.Domain.Entities;
using Logistics.Domain.Enums;
using Logistics.Infrastructure.Persistence.Converters;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Logistics.Infrastructure.Persistence.Configurations;

internal sealed class QuotationResponseConfiguration : IEntityTypeConfiguration<QuotationResponse>
{
    public void Configure(EntityTypeBuilder<QuotationResponse> builder)
    {
        builder.ToTable("quotation_responses", table =>
        {
            table.HasCheckConstraint("ck_quotation_responses_response_type_1", "response_type IN ('ACCEPTED','REJECTED','REVISION_REQUESTED')");
            table.HasCheckConstraint("ck_quote_response_comment", "response_type = 'ACCEPTED' OR length(trim(customer_comment)) > 0");
        });

        builder.HasKey(e => e.Id)
            .HasName("quotation_responses_pkey");

        builder.Property(e => e.Id)
            .HasColumnName("quotation_response_id")
            .ValueGeneratedOnAdd();

        builder.Property(e => e.QuotationId)
            .HasColumnName("quotation_id");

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

        builder.HasIndex(e => e.QuotationId)
            .HasDatabaseName("ux_quotation_responses_quotation_id")
            .IsUnique();

        builder.HasOne(e => e.Quotation)
            .WithOne()
            .HasForeignKey<QuotationResponse>(e => e.QuotationId)
            .OnDelete(DeleteBehavior.Restrict);
    }
}
