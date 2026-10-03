using Logistics.Domain.Entities;
using Logistics.Domain.Enums;
using Logistics.Infrastructure.Persistence.Converters;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Logistics.Infrastructure.Persistence.Configurations;

internal sealed class AccountConfiguration : IEntityTypeConfiguration<Account>
{
    public void Configure(EntityTypeBuilder<Account> builder)
    {
        builder.ToTable("accounts", table =>
        {
            table.HasCheckConstraint("accounts_failed_login_count_check", "(failed_login_count >= 0)");
            table.HasCheckConstraint("accounts_role_check", "((role)::text = ANY ((ARRAY['ADMIN'::character varying, 'DRIVER'::character varying])::text[]))");
            table.HasCheckConstraint("accounts_row_version_check", "(row_version >= 0)");
            table.HasCheckConstraint("accounts_status_check", "((status)::text = ANY ((ARRAY['ACTIVE'::character varying, 'LOCKED'::character varying])::text[]))");
            table.HasCheckConstraint("ck_accounts_password_hash", "(length(TRIM(BOTH FROM password_hash)) >= 40)");
            table.HasCheckConstraint("ck_accounts_temp_password", "((NOT must_change_password) OR (temporary_password_expires_at IS NOT NULL))");
            table.HasCheckConstraint("ck_accounts_updated", "(updated_at >= created_at)");
            table.HasCheckConstraint("ck_accounts_username", "(length(TRIM(BOTH FROM username)) >= 3)");
        });

        builder.HasKey(e => e.Id)
            .HasName("accounts_pkey");

        builder.Property(e => e.Id)
            .HasColumnName("account_id")
            .UseIdentityAlwaysColumn();

        builder.Property(e => e.Username)
            .HasColumnName("username")
            .HasMaxLength(100)
            .IsRequired();

        builder.Property(e => e.PasswordHash)
            .HasColumnName("password_hash")
            .HasMaxLength(500)
            .IsRequired();

        builder.Property(e => e.Role)
            .HasColumnName("role")
            .HasMaxLength(20)
            .HasConversion(new UpperSnakeCaseEnumConverter<AccountRole>());

        builder.Property(e => e.Status)
            .HasColumnName("status")
            .HasMaxLength(20)
            .HasConversion(new UpperSnakeCaseEnumConverter<AccountStatus>())
            .HasSentinel((AccountStatus)0)
            .HasDefaultValueSql("'ACTIVE'");

        builder.Property(e => e.MustChangePassword)
            .HasColumnName("must_change_password")
            .HasSentinel(true)
            .HasDefaultValueSql("true");

        builder.Property(e => e.TemporaryPasswordExpiresAt)
            .HasColumnName("temporary_password_expires_at")
            .HasColumnType("timestamptz");

        builder.Property(e => e.FailedLoginCount)
            .HasColumnName("failed_login_count")
            .HasDefaultValueSql("0");

        builder.Property(e => e.LockoutEndAt)
            .HasColumnName("lockout_end_at")
            .HasColumnType("timestamptz");

        builder.Property(e => e.PasswordChangedAt)
            .HasColumnName("password_changed_at")
            .HasColumnType("timestamptz");

        builder.Property(e => e.LastLoginAt)
            .HasColumnName("last_login_at")
            .HasColumnType("timestamptz");

        builder.Property(e => e.RowVersion)
            .HasColumnName("row_version")
            .IsConcurrencyToken()
            .HasDefaultValueSql("0")
            .ValueGeneratedOnAddOrUpdate();

        builder.Property(e => e.CreatedAt)
            .HasColumnName("created_at")
            .HasColumnType("timestamptz")
            .HasDefaultValueSql("CURRENT_TIMESTAMP");

        builder.Property(e => e.UpdatedAt)
            .HasColumnName("updated_at")
            .HasColumnType("timestamptz")
            .HasDefaultValueSql("CURRENT_TIMESTAMP")
            .ValueGeneratedOnAddOrUpdate();

        builder.HasIndex(e => new { e.Role, e.Status }, "ix_accounts_role_status")
            .HasDatabaseName("ix_accounts_role_status");

        builder.HasIndex(e => e.Role, "ux_accounts_single_admin")
            .HasDatabaseName("ux_accounts_single_admin")
            .IsUnique()
            .HasFilter("((role)::text = 'ADMIN'::text)");

        // Indexes on lower(...) are created by logistics_schema_reference.sql.
    }
}
