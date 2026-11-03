using Logistics.Domain.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Logistics.Infrastructure.Persistence.Configurations;

internal sealed class ContractDepositLinkConfiguration : IEntityTypeConfiguration<ContractDepositLink>
{
    public void Configure(EntityTypeBuilder<ContractDepositLink> builder)
    {
        builder.ToTable("contract_deposit_links", table =>
            table.HasCheckConstraint("ck_deposit_token_hash", "token_hash ~ '^[0-9a-f]{64}$'"));
        builder.HasKey(x => x.ContractId);
        builder.Property(x => x.ContractId).HasColumnName("contract_id");
        builder.Property(x => x.TokenHash).HasColumnName("token_hash").HasColumnType("char(64)").IsRequired();
        builder.Property(x => x.ProtectedToken).HasColumnName("protected_token").HasColumnType("text").IsRequired();
        builder.Property(x => x.ProtectedUrl).HasColumnName("protected_url").HasColumnType("text").IsRequired();
        builder.Property(x => x.CreatedAt).HasColumnName("created_at").HasColumnType("timestamptz")
            .HasDefaultValueSql("CURRENT_TIMESTAMP");
        builder.HasIndex(x => x.TokenHash).IsUnique().HasDatabaseName("contract_deposit_links_token_hash_key");
        builder.HasOne<Contract>().WithOne().HasForeignKey<ContractDepositLink>(x => x.ContractId)
            .OnDelete(DeleteBehavior.Restrict).HasConstraintName("contract_deposit_links_contract_id_fkey");
    }
}
