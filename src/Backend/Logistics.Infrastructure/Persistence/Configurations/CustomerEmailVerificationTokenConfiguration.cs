using Logistics.Domain.Entities;
using Logistics.Domain.Enums;
using Logistics.Infrastructure.Persistence.Converters;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Logistics.Infrastructure.Persistence.Configurations;

internal sealed class CustomerEmailVerificationTokenConfiguration : IEntityTypeConfiguration<CustomerEmailVerificationToken>
{
    public void Configure(EntityTypeBuilder<CustomerEmailVerificationToken> builder)
    {
        builder.ToTable("customer_email_verification_tokens", table =>
        {
            table.HasCheckConstraint("ck_customer_token_expiry", "(expires_at > created_at)");
            table.HasCheckConstraint("ck_customer_token_final", "(NOT ((used_at IS NOT NULL) AND (invalidated_at IS NOT NULL)))");
            table.HasCheckConstraint("ck_customer_token_used", "((used_at IS NULL) OR ((used_at >= created_at) AND (used_at <= expires_at)))");
            table.HasCheckConstraint("customer_email_verification_tokens_token_hash_check", "(length(TRIM(BOTH FROM token_hash)) >= 40)");
        });

        builder.HasKey(e => e.Id)
            .HasName("customer_email_verification_tokens_pkey");

        builder.Property(e => e.Id)
            .HasColumnName("verification_token_id")
            .UseIdentityAlwaysColumn();

        builder.Property(e => e.CustomerId)
            .HasColumnName("customer_id");

        builder.Property(e => e.Email)
            .HasColumnName("email")
            .HasMaxLength(255)
            .IsRequired();

        builder.Property(e => e.TokenHash)
            .HasColumnName("token_hash")
            .HasMaxLength(128)
            .IsRequired();

        builder.Property(e => e.CreatedAt)
            .HasColumnName("created_at")
            .HasColumnType("timestamptz")
            .HasDefaultValueSql("CURRENT_TIMESTAMP");

        builder.Property(e => e.ExpiresAt)
            .HasColumnName("expires_at")
            .HasColumnType("timestamptz");

        builder.Property(e => e.UsedAt)
            .HasColumnName("used_at")
            .HasColumnType("timestamptz");

        builder.Property(e => e.InvalidatedAt)
            .HasColumnName("invalidated_at")
            .HasColumnType("timestamptz");

        builder.Property(e => e.RequestedIpAddress)
            .HasColumnName("requested_ip_address")
            .HasColumnType("inet");

        builder.Property(e => e.UsedIpAddress)
            .HasColumnName("used_ip_address")
            .HasColumnType("inet");

        builder.HasIndex(e => e.TokenHash, "customer_email_verification_tokens_token_hash_key")
            .HasDatabaseName("customer_email_verification_tokens_token_hash_key")
            .IsUnique();

        builder.HasIndex(e => e.CustomerId, "ux_customer_pending_token")
            .HasDatabaseName("ux_customer_pending_token")
            .IsUnique()
            .HasFilter("((used_at IS NULL) AND (invalidated_at IS NULL))");

        builder.HasOne(e => e.Customer)
            .WithMany(e => e.EmailVerificationTokens)
            .HasForeignKey(e => e.CustomerId)
            .HasConstraintName("customer_email_verification_tokens_customer_id_fkey")
            .OnDelete(DeleteBehavior.Restrict);
    }
}
