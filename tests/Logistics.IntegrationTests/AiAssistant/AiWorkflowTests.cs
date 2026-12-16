using Logistics.Application.AiAssistant;
using Logistics.Application.Common.Exceptions;
using Logistics.Contracts.AiAssistant;
using Logistics.Contracts.TransportRequests;
using Logistics.Contracts.Trips;
using Logistics.Domain.Entities;
using Logistics.Domain.Enums;
using Logistics.Infrastructure.AiAssistant.Mcp;
using Logistics.Infrastructure.AiAssistant;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore;
using System.Text.Json.Nodes;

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

public sealed partial class AiWorkflowTests
{
    [Log36PostgreSqlFact]
    public async Task SharedPreviewHandlesWeightBoundariesMissingLocationAndDesiredTime()
    {
        foreach (var (weight, expected) in new[] { (0.001m, 1200d), (499.999m, 1200d), (500m, 1800d),
            (999.999m, 1800d), (1000m, 2400d), (1499.999m, 2400d), (1500m, 3600d), (2500m, 3600d), (2500.001m, -1d) })
        {
            var model = new McpProtocolTests.ScriptModel((round, _) => round == 1
                ? JsonNode.Parse("""{"role":"model","parts":[{"functionCall":{"name":"preview_transport_plan","args":{}}}]}""")!.AsObject()
                : JsonNode.Parse("""{"role":"model","parts":[{"text":"Kết quả từ backend."}]}""")!.AsObject());
            await using var db = fixture.Db(); var service = fixture.Service(db, model);
            var c = await service.StartAsync(new(), None);
            var payload = AiPostgreSqlFixture.Payload(await fixture.CustomerAsync(), weight);
            var node = JsonNode.Parse(AiJson.Write(payload))!;
            node["requestedPickupAt"] = DateTimeOffset.UtcNow.AddDays(10);
            node["requestedDeliveryAt"] = DateTimeOffset.UtcNow.AddDays(10).AddMinutes(1);
            c = await service.EditAsync(c.Id, new(0, AiJson.Read<CreateTransportRequestDraftRequest>(node.ToJsonString())), None);
            var result = await service.ChatAsync(c.Id, new(Guid.NewGuid(), c.Version, "Tính phương án"), None);
            var plan = result.Proposal!.Plan!;
            if (expected < 0) { Assert.Equal("InsufficientData", plan.Outcome); Assert.Null(plan.HandlingSeconds); }
            else
            {
                Assert.Equal(2 * expected, plan.HandlingSeconds); Assert.Equal(1800, plan.BufferSeconds);
                Assert.True(plan.DeliveryDifferenceSeconds > 0); Assert.Equal(plan.CompletionAt!.Value.AddMinutes(30), plan.OccupiedUntil);
            }
        }
    }
    [Log36PostgreSqlFact]
    public async Task ModelPreparePersistsIncompleteRowsAndCannotSilentlyDropThem()
    {
        var customer = await fixture.CustomerAsync(); var payload = AiPostgreSqlFixture.Payload(customer, confirmed: false);
        var node = JsonNode.Parse(AiJson.Write(payload))!; node["cargoLots"]![0]!["weightKg"] = null;
        var incomplete = AiJson.Read<CreateTransportRequestDraftRequest>(node.ToJsonString());
        var rounds = 0;
        var model = new McpProtocolTests.ScriptModel((_, contents) =>
        {
            rounds++;
            if (rounds is 1 or 2)
            {
                var argument = rounds == 1 ? JsonSerializerNode(incomplete) : JsonSerializerNode(new CreateTransportRequestDraftRequest { CustomerId = customer });
                return new JsonObject { ["role"] = "model", ["parts"] = new JsonArray(new JsonObject { ["functionCall"] =
                    new JsonObject { ["name"] = "prepare_request_draft", ["args"] = new JsonObject { ["payload"] = argument } } }) };
            }
            if (rounds == 3) Assert.Equal("RowsRequireReview", contents[^1]!["parts"]![0]!["functionResponse"]!["response"]!["error"]!.GetValue<string>());
            return JsonNode.Parse("""{"role":"model","parts":[{"text":"Cần bổ sung tổng kg của lô; bản xem trước vẫn giữ dòng."}]}""")!.AsObject();
        });
        await using var db = fixture.Db(); var service = fixture.Service(db, model); var c = await service.StartAsync(new(), None);
        c = await service.ChatAsync(c.Id, new(Guid.NewGuid(), c.Version, "Soạn nháp còn thiếu kg"), None);
        Assert.NotNull(c.Proposal); Assert.Single(c.Proposal.Payload.CargoLots); Assert.False(c.Proposal.Validation.CanCreateDraft);
        Assert.Equal("NeedsInformation", c.Turns[^1].Details!.StopReason);
        Assert.Contains("Tổng khối lượng (kg)", c.Turns[^1].Answer);
        Assert.Equal(1, c.Turns[^1].Details!.ModelCalls);
        var original = c.Proposal;
        c = await service.ChatAsync(c.Id, new(Guid.NewGuid(), c.Version, "Tạo nháp"), None);
        Assert.Single(c.Proposal!.Payload.CargoLots); Assert.Equal(original.Version, c.Proposal.Version);
        Assert.Contains(c.Turns[^1].Details!.Tools!, tool => tool.Code == "RowsRequireReview");
        await Assert.ThrowsAsync<ValidationException>(() => service.ConfirmAsync(c.Id, Confirm(c.Proposal), None));
    }
    private static JsonNode JsonSerializerNode(CreateTransportRequestDraftRequest input) =>
        Logistics.Infrastructure.AiAssistant.Mcp.AiProposalToolInput.ModelPayload(input);
    [Log36PostgreSqlFact]
    public async Task CancellationIsPersistedAndProviderFailureAfterCommitCannotHideOrRepeatCreatedRequest()
    {
        await using var db = fixture.Db();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var service = fixture.Service(db, new BlockingModel(entered, gate));
        var c = await service.StartAsync(new(), None);
        using var cancellation = new CancellationTokenSource();
        var running = service.ChatAsync(c.Id, new(Guid.NewGuid(), c.Version, "Hủy khi model đang chạy"), cancellation.Token);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(10)); cancellation.Cancel();
        var cancelled = await running.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal("Failed", Assert.Single(cancelled.Turns).Status); Assert.Equal("Cancelled", cancelled.Turns[0].ErrorCode);
        var throwing = new McpProtocolTests.ScriptModel((_, _) => throw new AiAssistantException("ProviderUnavailable"));
        service = fixture.Service(db, throwing);
        var (prepared, _) = await PreparedAsync(service);
        var created = await service.ConfirmAsync(prepared.Id, Confirm(prepared.Proposal!), None);
        Assert.Equal(0, throwing.Calls);
        var restored = await service.GetAsync(prepared.Id, None);
        var failure = await service.ChatAsync(restored.Id, new(Guid.NewGuid(), restored.Version, "Giải thích tiếp"), None);
        Assert.Equal("ProviderUnavailable", failure.Turns.Last().ErrorCode);
        Assert.Equal(created.RequestId, failure.Proposal!.RequestId);
        Assert.Equal(created, await service.ConfirmAsync(restored.Id, Confirm(restored.Proposal!), None));
    }
    [Log36PostgreSqlFact]
    public async Task ExpiredTurnIsRecoveredWithoutReplay()
    {
        await using var db = fixture.Db(); var service = fixture.Service(db, Answer()); var c = await service.StartAsync(new(), None);
        var key = Guid.NewGuid();
        var entity = await db.Set<AiConversation>().FindAsync(c.Id); entity!.LeaseId = Guid.NewGuid(); entity.LeaseUntil = DateTimeOffset.UtcNow.AddSeconds(-5);
        db.Add(new AiTurn { Id = entity.LeaseId.Value, ConversationId = c.Id, ClientMessageId = key, Sequence = 1,
            UserText = "Turn interrupted", CreatedAt = DateTimeOffset.UtcNow.AddMinutes(-1) });
        await db.SaveChangesAsync();
        var restored = await service.GetAsync(c.Id, None); Assert.Equal("Interrupted", Assert.Single(restored.Turns).Status);
        var replay = await service.ChatAsync(c.Id, new(key, c.Version, "Turn interrupted"), None);
        Assert.Single(replay.Turns);
        var next = await service.ChatAsync(c.Id, new(Guid.NewGuid(), replay.Version, "Tiếp tục"), None);
        Assert.Equal(2, next.Turns.Count); Assert.Equal("Interrupted", next.Turns[0].Status);
    }
    [Log36PostgreSqlFact]
    public async Task ExistingRequestContextIsExplicitReadOnlyAndOwnerIsEnforced()
    {
        await using var db = fixture.Db(); var service = fixture.Service(db, Answer());
        var (prepared, payload) = await PreparedAsync(service);
        var created = await service.ConfirmAsync(prepared.Id, Confirm(prepared.Proposal!), None);
        var request = await db.TransportRequests.AsNoTracking().SingleAsync(x => x.Id == created.RequestId);
        var context = await service.StartAsync(new(created.RequestId, request.RowVersion), None);
        await Assert.ThrowsAsync<BadRequestException>(() => service.EditAsync(context.Id, new(0, payload), None));
        await Assert.ThrowsAsync<BadRequestException>(() => service.ConfirmAsync(context.Id, Confirm(prepared.Proposal!), None));
        await Assert.ThrowsAsync<ConflictException>(() => service.StartAsync(new(created.RequestId, request.RowVersion + 100), None));
        var driver = new Account { Username = "ai-scope-" + Guid.NewGuid().ToString("N")[..12], PasswordHash = new string('x', 60),
            Role = AccountRole.Driver, Status = AccountStatus.Active, MustChangePassword = false, CreatedAt = DateTimeOffset.UtcNow, UpdatedAt = DateTimeOffset.UtcNow };
        db.Add(driver); await db.SaveChangesAsync();
        var foreign = new AiConversation { Id = Guid.NewGuid(), AdminId = driver.Id, Title = "Out of scope fixture",
            CreatedAt = DateTimeOffset.UtcNow, UpdatedAt = DateTimeOffset.UtcNow };
        db.Add(foreign); await db.SaveChangesAsync();
        await Assert.ThrowsAsync<NotFoundException>(() => service.GetAsync(foreign.Id, None));
    }
}

public sealed partial class AiWorkflowTests
{
    [Log36PostgreSqlFact]
    public async Task GeneralChatReadsExactRequestCodesAndIsolatesEachPlanAndProposal()
    {
        await using var db = fixture.Db();
        var setup = fixture.Service(db, Answer());
        var (oldDraft, _) = await PreparedAsync(setup);
        var old = await setup.ConfirmAsync(oldDraft.Id, Confirm(oldDraft.Proposal!), None);
        var (newDraft, _) = await PreparedAsync(setup);
        newDraft = await setup.EditAsync(newDraft.Id, new(newDraft.Proposal!.Version,
            WithTimes(AiPostgreSqlFixture.Payload(await fixture.CustomerAsync(), weight: 1600), FutureStart, FutureStart.AddHours(5))), None);
        var newer = await setup.ConfirmAsync(newDraft.Id, Confirm(newDraft.Proposal!), None);
        var suffix = Guid.NewGuid().ToString("N")[..8];
        var legacyCode = "REQ" + suffix;
        var newCode = "REQ-" + suffix;
        await db.Database.ExecuteSqlInterpolatedAsync($"UPDATE transport_requests SET request_code={legacyCode} WHERE request_id={old.RequestId}");
        await db.Database.ExecuteSqlInterpolatedAsync($"UPDATE transport_requests SET request_code={newCode} WHERE request_id={newer.RequestId}");
        var expected = await db.TransportRequests.AsNoTracking().Where(r => r.Id == old.RequestId || r.Id == newer.RequestId)
            .ToDictionaryAsync(r => r.Id, r => r.RowVersion);
        var model = new McpProtocolTests.ScriptModel((round, contents) =>
        {
            if (round == 1) return GeminiReviewProbe.Function("get_request_context", new() { ["requestCode"] = legacyCode.ToLowerInvariant() });
            if (round == 2)
            {
                var snapshot = ToolResponse(contents)["request"]!;
                Assert.Equal(legacyCode, snapshot["requestCode"]!.GetValue<string>());
                Assert.Equal(old.RequestId, snapshot["id"]!.GetValue<long>());
                Assert.Equal(expected[old.RequestId], snapshot["rowVersion"]!.GetValue<long>());
                var planCalls = GeminiReviewProbe.Function("preview_transport_plan", new() { ["requestCode"] = legacyCode });
                planCalls["parts"]!.AsArray().Add(GeminiReviewProbe.Function("preview_transport_plan", new() { ["requestCode"] = newCode })["parts"]![0]!.DeepClone());
                return planCalls;
            }
            var parts = contents[^1]!["parts"]!.AsArray();
            var plans = parts.Select(p => AiJson.Read<AiTimePlan>(p!["functionResponse"]!["response"]!.ToJsonString())).ToArray();
            Assert.Equal(new[] { legacyCode, newCode }, plans.Select(p => p.SourceRequestCode));
            Assert.Equal(new[] { 3600d, 7200d }, plans.Select(p => p.Plan.HandlingSeconds!.Value));
            Assert.NotEqual(plans[0].SourceFingerprint, plans[1].SourceFingerprint);
            return GeminiReviewProbe.Say($"Đã so sánh {legacyCode} và {newCode} theo hai hồ sơ riêng.");
        });
        var service = fixture.Service(db, model);
        var (general, _) = await PreparedAsync(service);
        var original = general.Proposal!;
        general = await service.ChatAsync(general.Id, new(Guid.NewGuid(), general.Version, $"So sánh {legacyCode} và {newCode}"), None);
        Assert.Null(general.RequestId);
        Assert.Equal("Completed", general.Turns[^1].Status);
        Assert.Equal(original.Fingerprint, general.Proposal!.Fingerprint);
        Assert.Equal(new[] { legacyCode, newCode }, general.PlanScenarios!.Select(p => p.SourceRequestCode));

        await db.Database.ExecuteSqlInterpolatedAsync($"UPDATE transport_requests SET requested_delivery_at={FutureStart.AddHours(6).ToUniversalTime()} WHERE request_id={old.RequestId}");
        var restored = await service.GetAsync(general.Id, None);
        Assert.Equal(newCode, Assert.Single(restored.PlanScenarios!).SourceRequestCode);
        Assert.Equal("Invalidated", restored.Cards!.Single(k => k.Data.Plan?.SourceRequestCode == legacyCode).Status);
    }

    [Log36PostgreSqlFact]
    public async Task GeneralChatMissingAmbiguousAndInjectedRequestArgumentsAreExplicit()
    {
        await using var db = fixture.Db();
        var setup = fixture.Service(db, Answer());
        var (firstDraft, _) = await PreparedAsync(setup);
        var first = await setup.ConfirmAsync(firstDraft.Id, Confirm(firstDraft.Proposal!), None);
        var (secondDraft, _) = await PreparedAsync(setup);
        var second = await setup.ConfirmAsync(secondDraft.Id, Confirm(secondDraft.Proposal!), None);
        var suffix = Guid.NewGuid().ToString("N")[..8];
        var firstCode = "REQ-case-" + suffix;
        var secondCode = "REQ-CASE-" + suffix;
        await db.Database.ExecuteSqlInterpolatedAsync($"UPDATE transport_requests SET request_code={firstCode} WHERE request_id={first.RequestId}");
        await db.Database.ExecuteSqlInterpolatedAsync($"UPDATE transport_requests SET request_code={secondCode} WHERE request_id={second.RequestId}");
        var attempts = new (JsonObject Args, string Error)[]
        {
            (new() { ["requestCode"] = "REQ-CaSe-" + suffix }, "AmbiguousRequestCode"),
            (new() { ["requestCode"] = firstCode + "9" }, "RequestNotFound"),
            (new() { ["requestId"] = first.RequestId, ["rowVersion"] = 1 }, "InvalidArguments")
        };
        foreach (var (args, error) in attempts)
        {
            var model = new McpProtocolTests.ScriptModel((round, contents) =>
            {
                if (round == 1) return GeminiReviewProbe.Function("get_request_context", args.DeepClone().AsObject());
                var result = ToolResponse(contents);
                Assert.Equal(error, result["error"]!.GetValue<string>());
                Assert.Null(result["request"]);
                return GeminiReviewProbe.Say("Bạn kiểm tra lại mã giúp mình.");
            });
            var service = fixture.Service(db, model);
            var c = await service.StartAsync(new(), None);
            c = await service.ChatAsync(c.Id, new(Guid.NewGuid(), c.Version, "Kiểm tra yêu cầu này"), None);
            Assert.Equal("Completed", c.Turns[^1].Status);
            Assert.Empty(c.PlanScenarios!);
        }
    }

    [Log36PostgreSqlFact]
    public async Task HistoryPaginatesGeneralAndLinkedConversationsForTheCurrentAdminOnly()
    {
        await using var db = fixture.Db();
        var service = fixture.Service(db, Answer());
        var (draft, _) = await PreparedAsync(service);
        var created = await service.ConfirmAsync(draft.Id, Confirm(draft.Proposal!), None);
        var request = await db.TransportRequests.AsNoTracking().SingleAsync(r => r.Id == created.RequestId);
        var foreign = new Account { Username = "ai-history-" + Guid.NewGuid().ToString("N")[..10], PasswordHash = new string('x', 60),
            Role = AccountRole.Driver, Status = AccountStatus.Active, MustChangePassword = false, CreatedAt = DateTimeOffset.UtcNow, UpdatedAt = DateTimeOffset.UtcNow };
        db.Add(foreign); await db.SaveChangesAsync();
        var now = DateTimeOffset.UtcNow.AddMinutes(10);
        var unowned = new AiConversation { Id = Guid.NewGuid(), AdminId = foreign.Id, Title = "Foreign fixture",
            CreatedAt = now.AddMinutes(1), UpdatedAt = now.AddMinutes(1) };
        db.Add(unowned);
        var linked = await service.StartAsync(new(request.Id, request.RowVersion), None);
        foreach (var saved in await db.Set<AiConversation>().Where(c => c.Id == linked.Id || c.Id == draft.Id).ToArrayAsync())
            saved.UpdatedAt = now.AddMinutes(-1);
        db.AddRange(Enumerable.Range(1, 51).Select(i => new AiConversation { Id = Guid.NewGuid(), AdminId = fixture.AdminId,
            Title = "History fixture", CreatedAt = now, UpdatedAt = now }));
        await db.SaveChangesAsync();
        var first = await service.HistoryAsync(0, None);
        Assert.Equal(50, first.Items.Count); Assert.Equal(50, first.NextOffset);
        var second = await service.HistoryAsync(first.NextOffset!.Value, None);
        Assert.Empty(first.Items.Select(s => s.Id).Intersect(second.Items.Select(s => s.Id)));
        Assert.Contains(second.Items, s => s.Id == linked.Id && s.RequestId == request.Id);
        Assert.Contains(second.Items, s => s.Id == draft.Id && s.RequestId is null);
        Assert.DoesNotContain(first.Items.Concat(second.Items), s => s.Id == unowned.Id);
        Assert.Contains(await service.ListAsync(request.Id, None), s => s.Id == linked.Id);
        await Assert.ThrowsAsync<BadRequestException>(() => service.HistoryAsync(-1, None));
        await Assert.ThrowsAsync<ForbiddenException>(() => fixture.Service(db, Answer(), new(foreign.Id, AccountRole.Driver)).HistoryAsync(0, None));
    }

    private static JsonNode ToolResponse(JsonArray contents) => contents[^1]!["parts"]![0]!["functionResponse"]!["response"]!;
}

public sealed partial class AiWorkflowTests
{
    [Log36PostgreSqlFact]
    public async Task WeightOnlyDraftUpdateAndSubmitPreserveHistoricalVolumeWithoutCollectingIt()
    {
        await using var db = fixture.Db();
        var writer = fixture.Services(db, Answer(), new AiPostgreSqlFixture.Actor(fixture.AdminId), null).Writer;
        var payload = AiPostgreSqlFixture.Payload(await fixture.CustomerAsync());
        var created = await writer.CreateDraftAsync(payload, None);
        Assert.Null(Assert.Single(created.CargoLots).VolumeM3);
        var archive = 99999999999.999m;
        await db.Database.ExecuteSqlInterpolatedAsync($"UPDATE cargo_lots SET volume_m3={archive} WHERE request_id={created.Request.Id}");
        await db.Database.ExecuteSqlInterpolatedAsync($"UPDATE transport_requests SET total_volume_m3={archive} WHERE request_id={created.Request.Id}");
        db.ChangeTracker.Clear();
        var node = JsonNode.Parse(AiJson.Write(payload))!;
        node.AsObject().Remove("sourceType"); // Update contract intentionally has no create-source field.
        node["rowVersion"] = await db.TransportRequests.AsNoTracking().Where(r => r.Id == created.Request.Id).Select(r => r.RowVersion).SingleAsync();
        foreach (var stop in node["stops"]!.AsArray().OfType<JsonObject>())
            stop["id"] = created.Stops.Single(s => s.ClientKey == stop["clientKey"]!.GetValue<Guid>()).Id;
        node["cargoLots"]![0]!["id"] = created.CargoLots[0].Id;
        node["cargoLots"]![0]!["weightKg"] = 600;
        var updated = await writer.UpdateDraftAsync(created.Request.Id,
            AiJson.Read<UpdateTransportRequestDraftRequest>(node.ToJsonString()), None);
        Assert.Equal(600, updated.Request.TotalWeightKg);
        Assert.Equal(archive, updated.Request.TotalVolumeM3);
        Assert.Equal(archive, Assert.Single(updated.CargoLots).VolumeM3);
        var submitted = await writer.SubmitAsync(created.Request.Id, new() { RowVersion = updated.Request.RowVersion }, None);
        Assert.Equal("PendingReview", submitted.Request.Status);
        Assert.Equal(archive, submitted.Request.TotalVolumeM3);
        Assert.Equal(archive, Assert.Single(submitted.CargoLots).VolumeM3);
    }

    [Fact]
    public void ModelPayloadOmitsLegacyVolumeAndOldPlanHistoryCannotBecomeCurrent()
    {
        var legacyNull = JsonNode.Parse(AiJson.Write(AiPostgreSqlFixture.Payload(1)))!;
        Assert.True(legacyNull["cargoLots"]![0]!.AsObject().ContainsKey("volumeM3"));
        Assert.Null(legacyNull["cargoLots"]![0]!["volumeM3"]);
        var oldJson = legacyNull.ToJsonString();
        Assert.Equal(Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(oldJson))),
            AiJson.Hash(oldJson)); // Historical null fields keep the exact canonical confirmation fingerprint.
        var node = JsonNode.Parse(AiJson.Write(AiPostgreSqlFixture.Payload(1)))!;
        node["cargoLots"]![0]!["volumeM3"] = 123456;
        var payload = AiJson.Read<CreateTransportRequestDraftRequest>(node.ToJsonString());
        Assert.Equal(123456, payload.CargoLots[0].VolumeM3); // Older payloads still deserialize.
        Assert.DoesNotContain("volumeM3", AiProposalToolInput.ModelPayload(payload).ToJsonString());
        var old = new PlanningResult("Calculated", "legacy", [], [], [], null, 1, 1, 1800, null, null, null, null, null, 2);
        var scenario = new AiTimePlan(Guid.NewGuid(), "Original", "Proposal", 1, "legacy", null, null, new(),
            old, old, null, null, DateTimeOffset.UtcNow, [], Assessment: new([], 500, 999, null, null,
                "NoEligibleDrivers", DateTimeOffset.UtcNow, [new("D", "Driver", "Truck", "Ineligible", ["VolumeCapacity: thiếu m³"])], 0, 0));
        var history = AiJson.Write(new AiPlanHistory(2, [scenario]));
        Assert.Empty(AiPlanHistory.Read(history).Scenarios);
        Assert.Null(AiPlanHistory.Latest(history));
        Assert.Null(AiPlanHistory.Latest(AiJson.Write(old)));
    }

    [Log36PostgreSqlFact]
    public async Task OldVolumePlanCardIsInvalidatedAndEditingProposalPreservesArchive()
    {
        await using var db = fixture.Db();
        var service = fixture.Service(db, Answer());
        var (conversation, payload) = await PreparedAsync(service);
        var p = await db.Set<AiProposal>().SingleAsync(p => p.ConversationId == conversation.Id);
        var node = JsonNode.Parse(p.Payload)!; node["cargoLots"]![0]!["volumeM3"] = 900;
        p.Payload = node.ToJsonString(); p.Fingerprint = AiJson.Hash(p.Payload);
        var old = new PlanningResult("Calculated", "old", [], [], [], null, 1, 1, 1800, null, null, null, null, null, 2);
        var scenario = new AiTimePlan(Guid.NewGuid(), "Original", "Proposal", p.Version, p.Fingerprint, null, null, new(),
            old, old, null, null, DateTimeOffset.UtcNow, [], Assessment: new([], 500, 900, null, null,
                "NoEligibleDrivers", DateTimeOffset.UtcNow, [new("D", "Driver", "Truck", "Ineligible", ["VolumeCapacity: thiếu m³"])], 0, 0));
        p.Plan = AiJson.Write(new AiPlanHistory(2, [scenario]));
        var card = new AiConversationCard { Id = Guid.NewGuid(), ConversationId = conversation.Id, Kind = "TransportPlan",
            Position = 99, Status = "Completed", ProposalId = p.Id, ProposalVersion = p.Version, Fingerprint = p.Fingerprint,
            Payload = AiJson.Write(new AiCardPayload(Plan: scenario)), CreatedAt = DateTimeOffset.UtcNow, UpdatedAt = DateTimeOffset.UtcNow };
        db.Add(card); await db.SaveChangesAsync(); db.ChangeTracker.Clear();
        var read = await service.GetAsync(conversation.Id, None);
        Assert.Equal("Invalidated", read.Cards!.Single(c => c.Id == card.Id).Status);
        Assert.Empty(read.Proposal!.PlanScenarios!); Assert.Null(read.Proposal.Plan);
        var edited = await service.EditAsync(conversation.Id, new(p.Version, payload), None);
        Assert.Equal(900, Assert.Single(edited.Proposal!.Payload.CargoLots).VolumeM3);
        Assert.Equal("Prepared", edited.Proposal.Status);
        Assert.Null(edited.Proposal.RequestId); // No implicit confirmation/create.
        Assert.Equal(900, AiJson.Read<CreateTransportRequestDraftRequest>(
            (await db.Set<AiProposal>().AsNoTracking().SingleAsync(x => x.Id == p.Id)).Payload).CargoLots[0].VolumeM3);
    }
}

public sealed partial class AiWorkflowTests
{
    [Log36PostgreSqlFact]
    public async Task SharedNamesReportExactFieldsAndKeepContactsAndCargoLinksWhileProposalIsIncomplete()
    {
        await using var db = fixture.Db(); var service = fixture.Service(db, Answer());
        var (conversation, payload) = await PreparedAsync(service);
        var edit = JsonNode.Parse(AiJson.Write(payload))!;
        edit["stops"]![0]!["contactName"] = "A";
        edit["cargoLots"]![0]!["cargoName"] = "123";
        var result = await service.EditAsync(conversation.Id, new(conversation.Proposal!.Version,
            AiJson.Read<CreateTransportRequestDraftRequest>(edit.ToJsonString())), None);
        var proposal = result.Proposal!;
        Assert.Contains(proposal.Validation.Issues, i => i.Field == "Stops[0].ContactName" && i.Message == RequestNameAttribute.Error("A", true));
        Assert.Contains(proposal.Validation.Issues, i => i.Field == "CargoLots[0].CargoName" && i.Message == RequestNameAttribute.Error("123", false));
        Assert.Equal(payload.Stops[0].ContactPhone, proposal.Payload.Stops[0].ContactPhone);
        Assert.Equal(payload.Stops[1].ContactName, proposal.Payload.Stops[1].ContactName);
        Assert.Equal(payload.CargoLots[0].PickupStopKey, proposal.Payload.CargoLots[0].PickupStopKey);
        Assert.Equal(payload.CargoLots[0].DeliveryStopKey, proposal.Payload.CargoLots[0].DeliveryStopKey);
        Assert.False(proposal.Validation.CanCreateDraft); Assert.Null(proposal.RequestId);
        await Assert.ThrowsAsync<ValidationException>(() => service.ConfirmAsync(result.Id, Confirm(proposal), None));
    }
}
