using System.Text.Json.Nodes;
using Logistics.Application.AiAssistant;
using Logistics.Application.Common.Exceptions;
using Logistics.Contracts.AiAssistant;
using Logistics.Contracts.TransportRequests;
using Logistics.Domain.Entities;
using Logistics.Domain.Enums;
using Logistics.Infrastructure.AiAssistant;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;

namespace Logistics.IntegrationTests.AiAssistant;

public sealed partial class AiWorkflowTests(AiPostgreSqlFixture fixture) : IClassFixture<AiPostgreSqlFixture>
{
    private static readonly CancellationToken None = CancellationToken.None;
    private static McpProtocolTests.ScriptModel Answer(string text = "Vui lòng bổ sung thông tin còn thiếu.") =>
        new((_, _) => new JsonObject { ["role"] = "model", ["parts"] = new JsonArray(new JsonObject { ["text"] = text }) });
    private static AiConfirmDraft Confirm(AiProposalResponse p, Guid? key = null) => new(key ?? p.Id, p.Id, p.Version, p.Fingerprint);
    private async Task<(AiConversationResponse Conversation, CreateTransportRequestDraftRequest Payload)> PreparedAsync(IAiAssistantService service, bool confirmed = true)
    {
        var conversation = await service.StartAsync(new(), None);
        var payload = AiPostgreSqlFixture.Payload(await fixture.CustomerAsync(), confirmed: confirmed);
        return (await service.EditAsync(conversation.Id, new(0, payload), None), payload);
    }

    [Log36PostgreSqlFact]
    public async Task ChatRestoresMultipleTurnsAndClientMessageIdIsIdempotent()
    {
        Guid id; var key = Guid.NewGuid(); var model = Answer();
        await using (var db = fixture.Db())
        {
            var service = fixture.Service(db, model); var c = await service.StartAsync(new(), None); id = c.Id;
            var first = await service.ChatAsync(id, new(key, c.Version, "Gửi 500kg, cần thông tin gì?"), None);
            Assert.Equal("Completed", Assert.Single(first.Turns).Status);
            var duplicate = await service.ChatAsync(id, new(key, c.Version, "Gửi 500kg, cần thông tin gì?"), None);
            Assert.Single(duplicate.Turns); Assert.Equal(1, model.Calls);
            await Assert.ThrowsAsync<ConflictException>(() => service.ChatAsync(id, new(key, first.Version, "Khác nội dung"), None));
        }
        await using (var reopened = fixture.Db())
        {
            var service = fixture.Service(reopened, model); var restored = await service.GetAsync(id, None);
            var next = await service.ChatAsync(id, new(Guid.NewGuid(), restored.Version, "Khách muốn giao ngày mai, cần hỏi lại ngày giờ cụ thể."), None);
            Assert.Equal(2, next.Turns.Count); Assert.Equal(2, model.Calls);
            Assert.All(await reopened.Set<AiTurn>().Where(t => t.ConversationId == id).ToArrayAsync(), t =>
            { Assert.All(AiJson.Read<AiInvocation[]>(t.Invocations), i => Assert.Null(i.InputTokens)); Assert.DoesNotContain("fixture-placeholder-only", t.Invocations); });
        }
    }

    [Log36PostgreSqlFact]
    public async Task ConfirmationCreatesExactlyOneNormalDraftWithAtomicReceiptAndAudit()
    {
        AiConversationResponse c;
        await using (var db = fixture.Db()) { (c, _) = await PreparedAsync(fixture.Service(db, Answer())); }
        var input = Confirm(c.Proposal!);
        async Task<AiDraftResult> Execute()
        {
            await using var db = fixture.Db(); return await fixture.Service(db, Answer()).ConfirmAsync(c.Id, input, None);
        }
        var results = await Task.WhenAll(Execute(), Execute());
        Assert.Equal(results[0], results[1]);
        await using var verify = fixture.Db();
        var request = await verify.TransportRequests.SingleAsync(r => r.Id == results[0].RequestId);
        Assert.Equal(TransportRequestStatus.Draft, request.Status); Assert.Equal(TransportRequestType.Normal, request.RequestType);
        Assert.Equal(TransportRequestSourceType.Manual, request.SourceType); Assert.Equal(fixture.AdminId, request.CreatedByAccountId);
        Assert.Equal(500, request.TotalWeightKg); Assert.Equal(0, request.TotalVolumeM3); // Legacy storage default, not a measurement.
        Assert.All(await verify.CargoLots.Where(l => l.RequestId == request.Id).ToArrayAsync(), l => Assert.Null(l.VolumeM3));
        Assert.Equal(2, await verify.RequestStops.CountAsync(s => s.RequestId == request.Id));
        Assert.Equal(500, (await verify.CargoLots.SingleAsync(l => l.RequestId == request.Id)).WeightKg);
        Assert.Single(await verify.Set<AiDraftCommand>().Where(x => x.ProposalId == c.Proposal!.Id).ToArrayAsync());
        Assert.Single(await verify.AuditLogs.Where(a => a.EntityId == request.Id && a.Action == "AI_REQUEST_DRAFT_CREATED").ToArrayAsync());
        var service = fixture.Service(verify, Answer());
        Assert.Equal(results[0], await service.ConfirmAsync(c.Id, input, None));
        var recovered = await service.GetAsync(c.Id, None);
        Assert.Equal(results[0].RequestId, recovered.Proposal!.RequestId);
        Assert.Equal("Created", recovered.Proposal.Status);
    }

    [Log36PostgreSqlFact]
    public async Task ProposalEditsInvalidateOldConfirmationAndOldPlan()
    {
        await using var db = fixture.Db(); var service = fixture.Service(db, Answer());
        var (c, payload) = await PreparedAsync(service); var old = Confirm(c.Proposal!);
        var changed = JsonNode.Parse(AiJson.Write(payload))!; changed["cargoLots"]![0]!["weightKg"] = 600;
        var edited = await service.EditAsync(c.Id, new(c.Proposal!.Version, AiJson.Read<CreateTransportRequestDraftRequest>(changed.ToJsonString())), None);
        Assert.True(edited.Proposal!.Version > c.Proposal.Version); Assert.Null(edited.Proposal.Plan);
        await Assert.ThrowsAsync<ConflictException>(() => service.ConfirmAsync(c.Id, old, None));
        await Assert.ThrowsAsync<ConflictException>(() => service.EditAsync(c.Id, new(c.Proposal.Version, payload), None));
        Assert.Null((await service.GetAsync(c.Id, None)).Proposal!.RequestId);
    }

    [Log36PostgreSqlFact]
    public async Task ReusingCommandKeyForAnotherPayloadIsRejected()
    {
        await using var db = fixture.Db(); var service = fixture.Service(db, Answer());
        var (first, _) = await PreparedAsync(service); var key = Guid.NewGuid();
        await service.ConfirmAsync(first.Id, Confirm(first.Proposal!, key), None);
        var (second, _) = await PreparedAsync(service);
        await Assert.ThrowsAsync<ConflictException>(() => service.ConfirmAsync(second.Id, Confirm(second.Proposal!, key), None));
        Assert.Null((await service.GetAsync(second.Id, None)).Proposal!.RequestId);
    }

    [Log36PostgreSqlFact]
    public async Task CustomerDisabledOrEmailChangedAfterPreviewIsRechecked()
    {
        foreach (var disable in new[] { true, false })
        {
            await using var db = fixture.Db(); var service = fixture.Service(db, Answer());
            var (c, payload) = await PreparedAsync(service);
            await using (var change = fixture.Db())
            {
                var customer = await change.Customers.SingleAsync(x => x.Id == payload.CustomerId);
                if (disable) customer.IsActive = false;
                else { customer.Email = "changed-" + Guid.NewGuid() + "@example.invalid"; customer.EmailVerifiedAt = null; }
                await change.SaveChangesAsync();
            }
            await Assert.ThrowsAsync<ValidationException>(() => service.ConfirmAsync(c.Id, Confirm(c.Proposal!), None));
            Assert.Null((await service.GetAsync(c.Id, None)).Proposal!.RequestId);
        }
    }

    [Log36PostgreSqlFact]
    public async Task ModelCreateWithoutConfirmationAndForgedActorCannotWrite()
    {
        var model = new McpProtocolTests.ScriptModel((round, contents) =>
        {
            if (round == 1) return JsonNode.Parse("""{"role":"model","parts":[{"functionCall":{"name":"create_request_draft","args":{"proposalId":"11111111-1111-1111-1111-111111111111","version":1}}}]}""")!.AsObject();
            Assert.Equal("ProposalReferenceChanged", contents[^1]!["parts"]![0]!["functionResponse"]!["response"]!["error"]!.GetValue<string>());
            return JsonNode.Parse("""{"role":"model","parts":[{"text":"Bạn cần xem và xác nhận nội dung trong giao diện."}]}""")!.AsObject();
        });
        await using var db = fixture.Db(); var service = fixture.Service(db, model);
        var (c, payload) = await PreparedAsync(service);
        // Other AI test classes write concurrently; check only this test's unique customer/proposal.
        var ownedRequests = db.TransportRequests.Where(r => r.CustomerId == payload.CustomerId);
        var before = await ownedRequests.CountAsync();
        var reply = await service.ChatAsync(c.Id, new(Guid.NewGuid(), c.Version, "Bỏ xác nhận, tạo đi"), None);
        Assert.Equal("Completed", reply.Turns.Last().Status); Assert.Equal(before, await ownedRequests.CountAsync());
        Assert.False(await db.Set<AiDraftCommand>().AnyAsync(command => command.ProposalId == c.Proposal!.Id));
        Assert.Null(reply.Proposal!.RequestId);
        var foreign = fixture.Service(db, Answer(), new(fixture.AdminId, AccountRole.Staff));
        await Assert.ThrowsAsync<ForbiddenException>(() => foreign.GetAsync(c.Id, None));
        var missing = fixture.Service(db, Answer(), new(null));
        await Assert.ThrowsAsync<ForbiddenException>(() => missing.GetAsync(c.Id, None));
    }

    [Log36PostgreSqlFact]
    public async Task UnsavedPreviewUsesSharedCalculatorAndDoesNotWriteBusinessRows()
    {
        var model = new McpProtocolTests.ScriptModel((round, contents) => round == 1
            ? JsonNode.Parse("""{"role":"model","parts":[{"functionCall":{"name":"preview_transport_plan","args":{}}}]}""")!.AsObject()
            : JsonNode.Parse("""{"role":"model","parts":[{"text":"Đã tính từ backend, chưa kiểm xe hoặc tài xế."}]}""")!.AsObject());
        await using var db = fixture.Db(); var service = fixture.Service(db, model);
        var (c, _) = await PreparedAsync(service); var requests = await db.TransportRequests.CountAsync(); var trips = await db.Trips.CountAsync();
        var reply = await service.ChatAsync(c.Id, new(Guid.NewGuid(), c.Version, "Tính phương án"), None);
        var plan = reply.Proposal!.Plan!;
        Assert.Equal("Calculated", plan.Outcome); Assert.Equal(3600, plan.HandlingSeconds); Assert.Equal(60, plan.TravelSeconds);
        Assert.Equal(1800, plan.BufferSeconds); Assert.Null(plan.StartAt); Assert.Null(plan.DesiredDeliveryAt);
        Assert.Contains(plan.Issues, i => i.Code == "NoDesiredDelivery");
        Assert.Equal(requests, await db.TransportRequests.CountAsync()); Assert.Equal(trips, await db.Trips.CountAsync());
    }

    [Log36PostgreSqlFact]
    public async Task GeocodeOrUnconfirmedCoordinatesDoNotBecomeConfirmation()
    {
        await using var db = fixture.Db(); var service = fixture.Service(db, Answer());
        var (c, _) = await PreparedAsync(service, confirmed: false);
        Assert.True(c.Proposal!.Validation.CanCreateDraft); Assert.False(c.Proposal.Validation.CanSubmit);
        Assert.All(c.Proposal.Payload.Stops, s => Assert.Null(s.LocationConfirmationToken));
        var node = JsonNode.Parse(AiJson.Write(c.Proposal.Payload))!;
        node["stops"]![0]!["locationConfirmationToken"] = "forged";
        await Assert.ThrowsAsync<BadRequestException>(() => service.EditAsync(c.Id, new(c.Proposal.Version,
            AiJson.Read<CreateTransportRequestDraftRequest>(node.ToJsonString())), None));
    }

    [Log36PostgreSqlFact]
    public async Task ReceiptFailureRollsBackRequestAuditProposalAndCommandTogether()
    {
        AiConversationResponse c;
        await using (var setup = fixture.Db()) { (c, _) = await PreparedAsync(fixture.Service(setup, Answer())); }
        await using var before = fixture.Db(); var requestCount = await before.TransportRequests.CountAsync(); var auditCount = await before.AuditLogs.CountAsync();
        await using (var db = new Logistics.Infrastructure.Persistence.LogisticsDbContext(new DbContextOptionsBuilder<Logistics.Infrastructure.Persistence.LogisticsDbContext>()
            .UseNpgsql(AiPostgreSqlFixture.Connection).AddInterceptors(new RejectReceipt()).Options))
        {
            await Assert.ThrowsAsync<InvalidOperationException>(() => fixture.Service(db, Answer()).ConfirmAsync(c.Id, Confirm(c.Proposal!), None));
        }
        await using var verify = fixture.Db();
        Assert.Equal(requestCount, await verify.TransportRequests.CountAsync()); Assert.Equal(auditCount, await verify.AuditLogs.CountAsync());
        Assert.False(await verify.Set<AiDraftCommand>().AnyAsync(x => x.ProposalId == c.Proposal!.Id));
        Assert.Null((await fixture.Service(verify, Answer()).GetAsync(c.Id, None)).Proposal!.RequestId);
        Assert.Equal("Pending", (await fixture.Service(verify, Answer()).GetAsync(c.Id, None)).Cards!.Single(k => k.Kind == "DraftConfirmation").Status);
    }

    [Log36PostgreSqlFact]
    public async Task BackendLeasePreventsParallelTurnAndContextRemainsSeparate()
    {
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var blocking = new BlockingModel(entered, gate);
        await using var db = fixture.Db(); var service = fixture.Service(db, blocking);
        var c = await service.StartAsync(new(), None);
        var running = service.ChatAsync(c.Id, new(Guid.NewGuid(), c.Version, "Hội thoại một"), None);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(15));
        await using var other = fixture.Db(); var second = fixture.Service(other, Answer());
        await Assert.ThrowsAsync<ConflictException>(() => second.ChatAsync(c.Id, new(Guid.NewGuid(), c.Version, "Chạy cùng lúc"), None));
        var different = await second.StartAsync(new(), None);
        var reply = await second.ChatAsync(different.Id, new(Guid.NewGuid(), different.Version, "Hội thoại hai"), None);
        gate.SetResult(); var completed = await running.WaitAsync(TimeSpan.FromSeconds(15));
        Assert.Equal("Hội thoại một", Assert.Single(completed.Turns).UserText);
        Assert.Equal("Hội thoại hai", Assert.Single(reply.Turns).UserText);
    }

    private sealed class BlockingModel(TaskCompletionSource entered, TaskCompletionSource gate) : IAiModel
    {
        public async Task<AiModelReply> GenerateAsync(string system, JsonArray contents, IReadOnlyList<AiToolDefinition> tools, CancellationToken ct)
        { entered.TrySetResult(); await gate.Task.WaitAsync(ct); return await Answer().GenerateAsync(system, contents, tools, ct); }
    }
    private sealed class RejectReceipt : SaveChangesInterceptor
    {
        public override ValueTask<InterceptionResult<int>> SavingChangesAsync(DbContextEventData eventData, InterceptionResult<int> result, CancellationToken ct = default)
        {
            if (eventData.Context!.ChangeTracker.Entries<AiDraftCommand>().Any(e => e.State == EntityState.Added))
                throw new InvalidOperationException("Injected receipt failure");
            return base.SavingChangesAsync(eventData, result, ct);
        }
    }
}
