using Logistics.Application.AiAssistant;
using Logistics.Contracts.AiAssistant;
using Logistics.Domain.Entities;
using Logistics.Infrastructure.AiAssistant;
using Microsoft.EntityFrameworkCore;

namespace Logistics.IntegrationTests.AiAssistant;

public sealed class AiRetryCheckpointTests(AiPostgreSqlFixture fixture) : IClassFixture<AiPostgreSqlFixture>
{
    [Log36PostgreSqlFact]
    public async Task FailedTurnWithCommittedPreviewReadsItInsteadOfRepeatingWriteOrModel()
    {
        await using var db = fixture.Db(); var model = new McpProtocolTests.ScriptModel((_, _) => throw new InvalidOperationException("Must read committed preview"));
        var service = fixture.Service(db, model); var c = await service.StartAsync(new(), default);
        c = await service.EditAsync(c.Id, new(0, AiPostgreSqlFixture.Payload(await fixture.CustomerAsync(), confirmed: false)), default);
        var card = Assert.Single(c.Cards!, k => k.Kind == "DraftConfirmation"); var p = c.Proposal!;
        var action = new AiVerifiedDraftAction("AwaitingLocation", p.Id, p.Version, p.Fingerprint, card.Id);
        var failed = new AiTurn { Id = Guid.NewGuid(), ConversationId = c.Id, ClientMessageId = Guid.NewGuid(), Sequence = 1,
            UserText = "Soạn yêu cầu từ dữ kiện đã có", Status = "Failed", ErrorCode = "Timeout", CreatedAt = DateTimeOffset.UtcNow,
            Invocations = AiJson.Write(new AiInvocation[] { new("TurnStart", "Assistant", "Started", 0, Source: "Message"),
                new("Tool", "prepare_request_draft", "Completed", 1, DraftAction: action) }) };
        db.Add(failed); await db.SaveChangesAsync();
        var retry = new AiChatInput(Guid.NewGuid(), c.Version, failed.UserText, failed.Id);
        c = await service.ChatAsync(c.Id, retry, default);
        Assert.Equal(0, model.Calls); Assert.Equal("PersistedDraftRecovered", c.Turns[^1].Details!.StopReason);
        Assert.Equal(card.Id, c.Turns[^1].DraftAction!.CardId); Assert.Equal(p.Version, c.Proposal!.Version);
        Assert.Equal("Failed", c.Turns[0].Status); Assert.Equal("Timeout", c.Turns[0].ErrorCode);
        Assert.Equal(1, await db.Set<AiProposal>().CountAsync(x => x.ConversationId == c.Id));
        Assert.Equal(c.Cards!.Count, (await service.ChatAsync(c.Id, retry, default)).Cards!.Count);
        Assert.False(await db.TransportRequests.AnyAsync(r => r.CustomerId == p.Payload.CustomerId));
    }
}
