using System.Text.RegularExpressions;
using Logistics.Domain.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Logistics.Infrastructure.Persistence.Configurations;

internal sealed class AiAssistantConfiguration : IEntityTypeConfiguration<AiConversation>, IEntityTypeConfiguration<AiTurn>,
    IEntityTypeConfiguration<AiProposal>, IEntityTypeConfiguration<AiDraftCommand>, IEntityTypeConfiguration<AiConversationCard>
{
    private static void Map<T>(EntityTypeBuilder<T> b, string table) where T : class
    {
        b.ToTable(table);
        b.HasKey("Id");
        foreach (var p in typeof(T).GetProperties())
            b.Property(p.Name).HasColumnName(Regex.Replace(p.Name, "([a-z0-9])([A-Z])", "$1_$2").ToLowerInvariant());
        b.Property("Id").ValueGeneratedNever();
    }
    public void Configure(EntityTypeBuilder<AiConversation> b)
    {
        Map(b, "ai_conversations");
        b.Property(x => x.Plan).HasColumnType("jsonb");
        b.Property(x => x.Workflow).HasColumnType("jsonb");
        b.Property(x => x.Version).IsConcurrencyToken();
        b.HasOne<Account>().WithMany().HasForeignKey(x => x.AdminId).OnDelete(DeleteBehavior.Restrict);
        b.HasOne<TransportRequest>().WithMany().HasForeignKey(x => x.RequestId).OnDelete(DeleteBehavior.Restrict);
        b.HasOne<Customer>().WithMany().HasForeignKey(x => x.SelectedCustomerId).OnDelete(DeleteBehavior.Restrict);
        b.HasIndex(x => new { x.AdminId, x.UpdatedAt });
    }
    public void Configure(EntityTypeBuilder<AiTurn> b)
    {
        Map(b, "ai_turns");
        b.Property(x => x.Invocations).HasColumnType("jsonb");
        b.HasOne<AiConversation>().WithMany().HasForeignKey(x => x.ConversationId).OnDelete(DeleteBehavior.Restrict);
        b.HasIndex(x => new { x.ConversationId, x.ClientMessageId }).IsUnique();
        b.HasIndex(x => new { x.ConversationId, x.Sequence }).IsUnique();
    }
    public void Configure(EntityTypeBuilder<AiProposal> b)
    {
        Map(b, "ai_proposals");
        b.Property(x => x.Version).IsConcurrencyToken();
        b.Property(x => x.Payload).HasColumnType("jsonb");
        b.Property(x => x.Validation).HasColumnType("jsonb");
        b.Property(x => x.Plan).HasColumnType("jsonb");
        b.HasOne<AiConversation>().WithMany().HasForeignKey(x => x.ConversationId).OnDelete(DeleteBehavior.Restrict);
        b.HasOne<Account>().WithMany().HasForeignKey(x => x.ConfirmedBy).OnDelete(DeleteBehavior.Restrict);
        b.HasOne<TransportRequest>().WithMany().HasForeignKey(x => x.CreatedRequestId).OnDelete(DeleteBehavior.Restrict);
        b.HasIndex(x => x.ConversationId).IsUnique();
        b.HasIndex(x => x.CreatedRequestId).IsUnique().HasFilter("created_request_id IS NOT NULL");
    }
    public void Configure(EntityTypeBuilder<AiDraftCommand> b)
    {
        Map(b, "ai_draft_commands");
        b.HasOne<Account>().WithMany().HasForeignKey(x => x.AdminId).OnDelete(DeleteBehavior.Restrict);
        b.HasOne<AiProposal>().WithMany().HasForeignKey(x => x.ProposalId).OnDelete(DeleteBehavior.Restrict);
        b.HasOne<TransportRequest>().WithMany().HasForeignKey(x => x.RequestId).OnDelete(DeleteBehavior.Restrict);
    }
    public void Configure(EntityTypeBuilder<AiConversationCard> b)
    {
        Map(b, "ai_conversation_cards");
        b.Property(x => x.Payload).HasColumnType("jsonb");
        b.Property(x => x.Result).HasColumnType("jsonb");
        b.HasOne<AiConversation>().WithMany().HasForeignKey(x => x.ConversationId).OnDelete(DeleteBehavior.Restrict);
        b.HasOne<AiTurn>().WithMany().HasForeignKey(x => x.TurnId).OnDelete(DeleteBehavior.Restrict);
        b.HasOne<AiProposal>().WithMany().HasForeignKey(x => x.ProposalId).OnDelete(DeleteBehavior.Restrict);
        b.HasIndex(x => new { x.ConversationId, x.Position }).IsUnique();
    }
}
