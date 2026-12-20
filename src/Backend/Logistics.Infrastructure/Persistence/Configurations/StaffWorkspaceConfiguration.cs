using Logistics.Domain.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Logistics.Infrastructure.Persistence.Configurations;

public sealed class StaffProfileConfiguration : IEntityTypeConfiguration<StaffProfile>
{
    public void Configure(EntityTypeBuilder<StaffProfile> b)
    {
        b.ToTable("staff_profiles");
        b.HasKey(x => x.AccountId);
        b.Property(x => x.AccountId).HasColumnName("account_id").ValueGeneratedNever();
        b.Property(x => x.StaffCode).HasColumnName("staff_code").HasMaxLength(30).IsRequired();
        b.HasIndex(x => x.StaffCode).IsUnique();
        b.Property(x => x.FullName).HasColumnName("full_name").HasMaxLength(200).IsRequired();
        b.Property(x => x.Phone).HasColumnName("phone").HasMaxLength(20);
        b.Property(x => x.Email).HasColumnName("email").HasMaxLength(254);
        b.Property(x => x.Department).HasColumnName("department").HasMaxLength(150);
        b.Property(x => x.JobTitle).HasColumnName("job_title").HasMaxLength(150);
        b.Property(x => x.UpdatedAt).HasColumnName("updated_at");
        b.Property(x => x.RowVersion).HasColumnName("row_version").IsConcurrencyToken();
        b.HasOne<Account>().WithOne().HasForeignKey<StaffProfile>(x => x.AccountId).OnDelete(DeleteBehavior.Restrict);
    }
}

public sealed class StaffNotificationReadConfiguration : IEntityTypeConfiguration<StaffNotificationRead>
{
    public void Configure(EntityTypeBuilder<StaffNotificationRead> b)
    {
        b.ToTable("staff_notification_reads");
        b.HasKey(x => new { x.AccountId, x.NotificationKey });
        b.Property(x => x.AccountId).HasColumnName("account_id");
        b.Property(x => x.NotificationKey).HasColumnName("notification_key").HasMaxLength(200);
        b.Property(x => x.ReadAt).HasColumnName("read_at");
        b.HasOne<Account>().WithMany().HasForeignKey(x => x.AccountId).OnDelete(DeleteBehavior.Restrict);
    }
}
