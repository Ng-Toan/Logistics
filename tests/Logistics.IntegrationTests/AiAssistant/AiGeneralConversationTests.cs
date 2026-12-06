using System.Text.Json.Nodes;
using Logistics.Application.Common.Exceptions;
using Logistics.Contracts.AiAssistant;
using Logistics.Domain.Entities;
using Logistics.Domain.Enums;
using Logistics.Infrastructure.AiAssistant;
using Microsoft.EntityFrameworkCore;

namespace Logistics.IntegrationTests.AiAssistant;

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
