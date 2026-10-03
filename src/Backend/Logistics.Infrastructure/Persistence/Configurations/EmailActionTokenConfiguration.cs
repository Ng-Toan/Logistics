using Logistics.Domain.Entities;
using Logistics.Domain.Enums;
using Logistics.Infrastructure.Persistence.Converters;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Logistics.Infrastructure.Persistence.Configurations;

internal sealed class EmailActionTokenConfiguration : IEntityTypeConfiguration<EmailActionToken>
{
    public void Configure(EntityTypeBuilder<EmailActionToken> builder)
    {
        builder.ToTable("email_action_tokens", table =>
        {
            table.HasCheckConstraint("ck_email_action_expiry", "(expires_at > created_at)");
            table.HasCheckConstraint("ck_email_action_used", "(((used_at IS NULL) AND (selected_action IS NULL)) OR ((used_at >= created_at) AND (used_at <= expires_at) AND (selected_action IS NOT NULL)))");
            table.HasCheckConstraint("email_action_tokens_related_entity_id_check", "(related_entity_id > 0)");
            table.HasCheckConstraint("email_action_tokens_scope_check", "((scope)::text = ANY ((ARRAY['QUOTATION'::character varying, 'CONTRACT'::character varying])::text[]))");
            table.HasCheckConstraint("email_action_tokens_selected_action_check", "((selected_action)::text = ANY ((ARRAY['ACCEPTED'::character varying, 'REJECTED'::character varying, 'REVISION_REQUESTED'::character varying])::text[]))");
            table.HasCheckConstraint("email_action_tokens_token_hash_check", "(length(TRIM(BOTH FROM token_hash)) >= 40)");
        });

        builder.HasKey(e => e.Id)
            .HasName("email_action_tokens_pkey");

        builder.Property(e => e.Id)
            .HasColumnName("email_action_token_id")
            .UseIdentityAlwaysColumn();

        builder.Property(e => e.EmailDeliveryLogId)
            .HasColumnName("email_delivery_log_id");

        builder.Property(e => e.Scope)
            .HasColumnName("scope")
            .HasMaxLength(20)
            .HasConversion(new UpperSnakeCaseEnumConverter<EmailActionScope>());

        builder.Property(e => e.RelatedEntityId)
            .HasColumnName("related_entity_id");

        builder.Property(e => e.RecipientEmail)
            .HasColumnName("recipient_email")
            .HasMaxLength(255)
            .IsRequired();

        builder.Property(e => e.TokenHash)
            .HasColumnName("token_hash")
            .HasMaxLength(128)
            .IsRequired();

        builder.Property(e => e.ExpiresAt)
            .HasColumnName("expires_at")
            .HasColumnType("timestamptz");

        builder.Property(e => e.UsedAt)
            .HasColumnName("used_at")
            .HasColumnType("timestamptz");

        builder.Property(e => e.SelectedAction)
            .HasColumnName("selected_action")
            .HasMaxLength(30)
            .HasConversion(new UpperSnakeCaseEnumConverter<CustomerResponseType>());

        builder.Property(e => e.CreatedAt)
            .HasColumnName("created_at")
            .HasColumnType("timestamptz")
            .HasDefaultValueSql("CURRENT_TIMESTAMP");

        builder.HasIndex(e => e.TokenHash, "email_action_tokens_token_hash_key")
            .HasDatabaseName("email_action_tokens_token_hash_key")
            .IsUnique();

        builder.HasOne(e => e.EmailDeliveryLog)
            .WithMany()
            .HasForeignKey(e => e.EmailDeliveryLogId)
            .HasConstraintName("email_action_tokens_email_delivery_log_id_fkey")
            .OnDelete(DeleteBehavior.Restrict);
    }
}
