using Logistics.Domain.Entities;
using Logistics.Domain.Enums;
using Logistics.Infrastructure.Persistence.Converters;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Logistics.Infrastructure.Persistence.Configurations;

internal sealed class RefreshTokenConfiguration : IEntityTypeConfiguration<RefreshToken>
{
    public void Configure(EntityTypeBuilder<RefreshToken> builder)
    {
        builder.ToTable("refresh_tokens", table =>
        {
            table.HasCheckConstraint("ck_refresh_expiry", "(expires_at > created_at)");
            table.HasCheckConstraint("ck_refresh_hash", "(length(TRIM(BOTH FROM token_hash)) >= 40)");
            table.HasCheckConstraint("ck_refresh_reason", "(((revoked_at IS NULL) AND (revoke_reason IS NULL)) OR ((revoked_at IS NOT NULL) AND (length(TRIM(BOTH FROM revoke_reason)) > 0)))");
            table.HasCheckConstraint("ck_refresh_replaced", "((replaced_by_token_id IS NULL) OR ((revoked_at IS NOT NULL) AND (replaced_by_token_id <> refresh_token_id)))");
            table.HasCheckConstraint("ck_refresh_revoked", "((revoked_at IS NULL) OR (revoked_at >= created_at))");
        });

        builder.HasKey(e => e.Id)
            .HasName("refresh_tokens_pkey");

        builder.Property(e => e.Id)
            .HasColumnName("refresh_token_id")
            .UseIdentityAlwaysColumn();

        builder.Property(e => e.AccountId)
            .HasColumnName("account_id");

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

        builder.Property(e => e.RevokedAt)
            .HasColumnName("revoked_at")
            .HasColumnType("timestamptz");

        builder.Property(e => e.RevokeReason)
            .HasColumnName("revoke_reason")
            .HasMaxLength(250);

        builder.Property(e => e.ReplacedByTokenId)
            .HasColumnName("replaced_by_token_id");

        builder.Property(e => e.DeviceName)
            .HasColumnName("device_name")
            .HasMaxLength(200);

        builder.Property(e => e.IpAddress)
            .HasColumnName("ip_address")
            .HasColumnType("inet");

        builder.Property(e => e.UserAgent)
            .HasColumnName("user_agent")
            .HasMaxLength(500);

        builder.HasIndex(e => e.ReplacedByTokenId, "refresh_tokens_replaced_by_token_id_key")
            .HasDatabaseName("refresh_tokens_replaced_by_token_id_key")
            .IsUnique();

        builder.HasIndex(e => e.TokenHash, "refresh_tokens_token_hash_key")
            .HasDatabaseName("refresh_tokens_token_hash_key")
            .IsUnique();

        builder.HasIndex(e => new { e.AccountId, e.ExpiresAt }, "ix_refresh_account_active")
            .HasDatabaseName("ix_refresh_account_active")
            .HasFilter("(revoked_at IS NULL)");

        builder.HasOne(e => e.Account)
            .WithMany()
            .HasForeignKey(e => e.AccountId)
            .HasConstraintName("refresh_tokens_account_id_fkey")
            .OnDelete(DeleteBehavior.Restrict);

        builder.HasOne(e => e.ReplacedByToken)
            .WithOne()
            .HasForeignKey<RefreshToken>(e => e.ReplacedByTokenId)
            .HasConstraintName("refresh_tokens_replaced_by_token_id_fkey")
            .OnDelete(DeleteBehavior.SetNull);
    }
}
