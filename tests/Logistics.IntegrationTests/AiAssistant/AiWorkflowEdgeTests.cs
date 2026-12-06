using System.Text.Json.Nodes;
using Logistics.Application.AiAssistant;
using Logistics.Application.Common.Exceptions;
using Logistics.Contracts.TransportRequests;
using Logistics.Domain.Entities;
using Logistics.Domain.Enums;
using Logistics.Infrastructure.AiAssistant;
using Microsoft.EntityFrameworkCore;

namespace Logistics.IntegrationTests.AiAssistant;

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
            if (rounds is 1 or 3)
            {
                var argument = rounds == 1 ? JsonSerializerNode(incomplete) : JsonSerializerNode(new CreateTransportRequestDraftRequest { CustomerId = customer });
                return new JsonObject { ["role"] = "model", ["parts"] = new JsonArray(new JsonObject { ["functionCall"] =
                    new JsonObject { ["name"] = "prepare_request_draft", ["args"] = new JsonObject { ["payload"] = argument } } }) };
            }
            if (rounds == 2)
                Assert.Contains("weightKg", contents[^1]!.ToJsonString(), StringComparison.OrdinalIgnoreCase);
            if (rounds == 4) Assert.Equal("RowsRequireReview", contents[^1]!["parts"]![0]!["functionResponse"]!["response"]!["error"]!.GetValue<string>());
            return JsonNode.Parse("""{"role":"model","parts":[{"text":"Cần bổ sung tổng kg của lô; bản xem trước vẫn giữ dòng."}]}""")!.AsObject();
        });
        await using var db = fixture.Db(); var service = fixture.Service(db, model); var c = await service.StartAsync(new(), None);
        c = await service.ChatAsync(c.Id, new(Guid.NewGuid(), c.Version, "Soạn nháp còn thiếu kg"), None);
        Assert.NotNull(c.Proposal); Assert.Single(c.Proposal.Payload.CargoLots); Assert.False(c.Proposal.Validation.CanCreateDraft);
        Assert.Equal("Completed", c.Turns[^1].Details!.StopReason);
        Assert.Contains("Cần bổ sung tổng kg", c.Turns[^1].Answer);
        Assert.Equal(2, c.Turns[^1].Details!.ModelCalls);
        var original = c.Proposal;
        c = await service.ChatAsync(c.Id, new(Guid.NewGuid(), c.Version, "Tạo nháp"), None);
        Assert.Single(c.Proposal!.Payload.CargoLots); Assert.Equal(original.Version, c.Proposal.Version);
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
