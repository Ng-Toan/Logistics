using Logistics.Application.AiAssistant;
using Logistics.Application.Common.Exceptions;
using Logistics.Contracts.AiAssistant;
using Logistics.Domain.Entities;
using Logistics.Infrastructure.AiAssistant;
using Microsoft.EntityFrameworkCore;
using System.Net;
using System.Text.Json.Nodes;

namespace Logistics.IntegrationTests.AiAssistant;

public sealed class AiRetryWorkflowTests(AiPostgreSqlFixture fixture) : IClassFixture<AiPostgreSqlFixture>
{
    [Log36PostgreSqlFact]
    public async Task InitialMalformedCustomerLookupGetsOneSafeRepairBeforeAnyToolExecutes()
    {
        await using var db = fixture.Db(); var customer = await fixture.CustomerAsync();
        var code = await db.Customers.Where(c => c.Id == customer).Select(c => c.CustomerCode).SingleAsync();
        using var model = new GeminiReviewProbe { Script = (round, _, _) => round == 1 ? Malformed() :
            GeminiReviewProbe.Reply(GeminiReviewProbe.Function("search_customers", new() { ["query"] = code, ["purpose"] = "SelectForDraft" })) };
        var service = fixture.Service(db, model); var c = await service.StartAsync(new(), default);
        c = await service.ChatAsync(c.Id, new(Guid.NewGuid(), c.Version, "Soạn yêu cầu vận chuyển 500 kg cho khách " + code), default);
        Assert.Equal("Waiting", c.Turns[^1].Status); Assert.Null(c.Turns[^1].ErrorCode);
        Assert.Equal(2, c.Turns[^1].Details!.ModelCalls); Assert.Equal(1, c.Turns[^1].Details!.ToolCalls);
        Assert.Single(c.Cards!, k => k.Kind == "CustomerChoice"); Assert.Null(c.Proposal);
        Assert.False(await db.TransportRequests.AnyAsync(r => r.CustomerId == customer));
    }

    [Log36PostgreSqlTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Provider503ThenMalformedRetryRetainsSelectedCustomerAndPreparesOnce(bool legacyMessageRetry)
    {
        await using var db = fixture.Db();
        var customer = await fixture.CustomerAsync();
        var code = await db.Customers.Where(c => c.Id == customer).Select(c => c.CustomerCode).SingleAsync();
        var payload = AiProposalReferenceTests.Input(); payload["payload"]!["customerId"] = customer;
        using var model = new GeminiReviewProbe { Script = (round, _, _) => round switch
        {
            1 => GeminiReviewProbe.Reply(GeminiReviewProbe.Function("search_customers", new() { ["query"] = code, ["purpose"] = "SelectForDraft" })),
            2 => new(HttpStatusCode.ServiceUnavailable),
            _ => Malformed()
        }};
        var service = fixture.Service(db, model);
        var c = await service.StartAsync(new(), default);
        c = await service.ChatAsync(c.Id, new(Guid.NewGuid(), c.Version, "Soạn yêu cầu 2 điểm lấy, gạo 1000 kg và 10 thùng quần áo."), default);
        var choice = Assert.Single(c.Cards!, card => card.Kind == "CustomerChoice");
        var selection = new AiCardAction(Guid.NewGuid(), "SelectCustomer", customer);
        c = await service.ActOnCardAsync(c.Id, choice.Id, selection, default);
        var failed = c.Turns[^1];
        Assert.Equal("ProviderUnavailable", failed.ErrorCode); Assert.Equal(2, failed.Details!.HttpAttempts);
        Assert.Equal("Completed", c.Cards!.Single(card => card.Id == choice.Id).Status);
        Assert.Null(c.Proposal);
        if (legacyMessageRetry)
        {
            c = await service.ChatAsync(c.Id, new(Guid.NewGuid(), c.Version, failed.UserText), default);
            failed = c.Turns[^1];
            Assert.Equal("Message", failed.Details!.Source); Assert.Equal("IncompleteModelOutput", failed.ErrorCode);
        }
        var recoveryRound = model.LogicalCalls + 2;
        model.Script = (round, _, _) => round < recoveryRound ? Malformed() :
            GeminiReviewProbe.Reply(GeminiReviewProbe.Say(payload.ToJsonString()));
        var retry = new AiChatInput(Guid.NewGuid(), c.Version, failed.UserText, failed.Id);
        c = await service.ChatAsync(c.Id, retry, default);
        var continued = c.Turns[^1];
        Assert.Null(continued.ErrorCode); Assert.Equal("NeedsInformation", continued.DraftAction?.State);
        Assert.Equal("Retry", continued.Details!.Source); Assert.Equal(failed.Id, continued.Details.ParentTurnId);
        Assert.Equal(selection.CommandKey, continued.Details.ActionId); Assert.Equal(2, continued.Details.ModelCalls);
        Assert.Equal(3, c.Proposal!.Payload.Stops.Count); Assert.Equal(2, c.Proposal.Payload.CargoLots.Count);
        Assert.Equal(customer, c.Proposal.Payload.CustomerId); Assert.Null(c.Proposal.Payload.CargoLots[1].WeightKg);
        Assert.Contains("Quần áo", continued.Answer); Assert.Contains("Tổng khối lượng (kg)", continued.Answer);
        var modelCalls = model.LogicalCalls;
        c = await service.ChatAsync(c.Id, retry, default); // Lost response/replay returns the persisted result.
        Assert.Equal(continued.Id, c.Turns[^1].Id); Assert.Equal(modelCalls, model.LogicalCalls);
        Assert.Single(await db.Set<AiProposal>().AsNoTracking().Where(p => p.ConversationId == c.Id).ToArrayAsync());
        Assert.False(await db.TransportRequests.AnyAsync(r => r.CustomerId == customer));
        await Assert.ThrowsAsync<ConflictException>(() => service.ChatAsync(c.Id, retry with { RetryOfTurnId = c.Turns[0].Id }, default));
        Assert.Equal(modelCalls, model.LogicalCalls);
    }

    [Log36PostgreSqlFact]
    public async Task RetryCannotTargetAnotherConversationChangeTheTextOrSupersedeNewerWork()
    {
        await using var db = fixture.Db(); using var model = new GeminiReviewProbe();
        var service = fixture.Service(db, model); var c = await service.StartAsync(new(), default);
        var foreign = await service.StartAsync(new(), default);
        AiTurn Failed(Guid conversation) => new() { Id = Guid.NewGuid(), ClientMessageId = Guid.NewGuid(), ConversationId = conversation,
            Sequence = 1, UserText = "Nội dung gốc", Status = "Failed", ErrorCode = "ProviderUnavailable", CreatedAt = DateTimeOffset.UtcNow };
        var own = Failed(c.Id); var other = Failed(foreign.Id); db.AddRange(own, other); await db.SaveChangesAsync();
        await Assert.ThrowsAsync<NotFoundException>(() => service.ChatAsync(c.Id, new(Guid.NewGuid(), c.Version, own.UserText, other.Id), default));
        await Assert.ThrowsAsync<ConflictException>(() => service.ChatAsync(c.Id, new(Guid.NewGuid(), c.Version, "Nội dung khác", own.Id), default));
        own.Status = "Completed"; await db.SaveChangesAsync();
        await Assert.ThrowsAsync<ConflictException>(() => service.ChatAsync(c.Id, new(Guid.NewGuid(), c.Version, own.UserText, own.Id), default));
        own.Status = "Failed";
        db.Add(new AiTurn { Id = Guid.NewGuid(), ClientMessageId = Guid.NewGuid(), ConversationId = c.Id, Sequence = 2,
            UserText = "Khách đã yêu cầu nội dung mới", Status = "Completed", CreatedAt = DateTimeOffset.UtcNow });
        await db.SaveChangesAsync();
        await Assert.ThrowsAsync<ConflictException>(() => service.ChatAsync(c.Id, new(Guid.NewGuid(), c.Version, own.UserText, own.Id), default));
        Assert.Equal(0, model.LogicalCalls);
    }

    private static HttpResponseMessage Malformed() => new(HttpStatusCode.OK) { Content = new StringContent("""
        {"candidates":[{"finishReason":"MALFORMED_FUNCTION_CALL","content":{"parts":[{"text":"fixture"}]}}]}
        """) };
}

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
