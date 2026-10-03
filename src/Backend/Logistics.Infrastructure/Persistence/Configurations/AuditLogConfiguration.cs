using Logistics.Domain.Entities;
using Logistics.Domain.Enums;
using Logistics.Infrastructure.Persistence.Converters;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Logistics.Infrastructure.Persistence.Configurations;

internal sealed class AuditLogConfiguration : IEntityTypeConfiguration<AuditLog>
{
    public void Configure(EntityTypeBuilder<AuditLog> builder)
    {
        builder.ToTable("audit_logs", table =>
        {
            table.HasCheckConstraint("audit_logs_action_check", "(length(TRIM(BOTH FROM action)) > 0)");
            table.HasCheckConstraint("audit_logs_actor_type_check", "((actor_type)::text = ANY ((ARRAY['ADMIN'::character varying, 'DRIVER'::character varying, 'SYSTEM'::character varying, 'CUSTOMER_EMAIL'::character varying])::text[]))");
            table.HasCheckConstraint("audit_logs_description_check", "(length(TRIM(BOTH FROM description)) > 0)");
            table.HasCheckConstraint("audit_logs_entity_id_check", "((entity_id IS NULL) OR (entity_id > 0))");
            table.HasCheckConstraint("audit_logs_entity_type_check", "(length(TRIM(BOTH FROM entity_type)) > 0)");
            table.HasCheckConstraint("audit_logs_metadata_check", "((metadata IS NULL) OR (jsonb_typeof(metadata) = 'object'::text))");
            table.HasCheckConstraint("ck_audit_actor", "((((actor_type)::text = ANY ((ARRAY['ADMIN'::character varying, 'DRIVER'::character varying])::text[])) AND (actor_account_id IS NOT NULL)) OR (((actor_type)::text = ANY ((ARRAY['SYSTEM'::character varying, 'CUSTOMER_EMAIL'::character varying])::text[])) AND (actor_account_id IS NULL)))");
        });

        builder.HasKey(e => e.Id)
            .HasName("audit_logs_pkey");

        builder.Property(e => e.Id)
            .HasColumnName("audit_log_id")
            .UseIdentityAlwaysColumn();

        builder.Property(e => e.ActorAccountId)
            .HasColumnName("actor_account_id");

        builder.Property(e => e.ActorType)
            .HasColumnName("actor_type")
            .HasMaxLength(30)
            .HasConversion(new UpperSnakeCaseEnumConverter<AuditActorType>());

        builder.Property(e => e.Action)
            .HasColumnName("action")
            .HasMaxLength(100)
            .IsRequired();

        builder.Property(e => e.EntityType)
            .HasColumnName("entity_type")
            .HasMaxLength(50)
            .IsRequired();

        builder.Property(e => e.EntityId)
            .HasColumnName("entity_id");

        builder.Property(e => e.Description)
            .HasColumnName("description")
            .HasColumnType("text")
            .IsRequired();

        builder.Property(e => e.Reason)
            .HasColumnName("reason")
            .HasColumnType("text");

        builder.Property(e => e.CorrelationId)
            .HasColumnName("correlation_id")
            .HasMaxLength(100);

        builder.Property(e => e.IpAddress)
            .HasColumnName("ip_address")
            .HasColumnType("inet");

        builder.Property(e => e.UserAgent)
            .HasColumnName("user_agent")
            .HasMaxLength(500);

        builder.Property(e => e.Metadata)
            .HasColumnName("metadata")
            .HasColumnType("jsonb");

        builder.Property(e => e.CreatedAt)
            .HasColumnName("created_at")
            .HasColumnType("timestamptz")
            .HasDefaultValueSql("CURRENT_TIMESTAMP");

        builder.HasIndex(e => new { e.ActorAccountId, e.CreatedAt }, "ix_audit_actor")
            .HasDatabaseName("ix_audit_actor")
            .IsDescending(false, true);

        builder.HasIndex(e => new { e.EntityType, e.EntityId, e.CreatedAt }, "ix_audit_entity")
            .HasDatabaseName("ix_audit_entity")
            .IsDescending(false, false, true);

        builder.HasOne(e => e.ActorAccount)
            .WithMany()
            .HasForeignKey(e => e.ActorAccountId)
            .HasConstraintName("audit_logs_actor_account_id_fkey")
            .OnDelete(DeleteBehavior.Restrict);
    }
}
