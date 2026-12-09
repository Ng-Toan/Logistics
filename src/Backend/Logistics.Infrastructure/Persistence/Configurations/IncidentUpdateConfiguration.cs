using Logistics.Domain.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Logistics.Infrastructure.Persistence.Configurations;

internal sealed class IncidentUpdateConfiguration : IEntityTypeConfiguration<IncidentUpdate>
{
    public void Configure(EntityTypeBuilder<IncidentUpdate> builder)
    {
        builder.ToTable("incident_updates", table => table.HasCheckConstraint("incident_updates_description_check", "length(trim(description)) > 0"));
        builder.HasKey(item => item.Id);
        builder.Property(item => item.Id).HasColumnName("incident_update_id").UseIdentityAlwaysColumn();
        builder.Property(item => item.IncidentId).HasColumnName("incident_id");
        builder.Property(item => item.AuthorAccountId).HasColumnName("author_account_id");
        builder.Property(item => item.RequestId).HasColumnName("request_id");
        builder.Property(item => item.Description).HasColumnName("description");
        builder.Property(item => item.CreatedAt).HasColumnName("created_at");
        builder.HasIndex(item => new { item.AuthorAccountId, item.RequestId }).IsUnique();
        builder.HasIndex(item => new { item.IncidentId, item.CreatedAt, item.Id }).HasDatabaseName("ix_incident_updates_incident");
        builder.HasOne<Incident>().WithMany().HasForeignKey(item => item.IncidentId)
            .HasConstraintName("incident_updates_incident_id_fkey").OnDelete(DeleteBehavior.Restrict);
        builder.HasOne<Account>().WithMany().HasForeignKey(item => item.AuthorAccountId)
            .HasConstraintName("incident_updates_author_account_id_fkey").OnDelete(DeleteBehavior.Restrict);
    }
}
