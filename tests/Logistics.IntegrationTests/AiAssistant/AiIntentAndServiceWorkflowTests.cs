using Logistics.Application.AiAssistant;
using Logistics.Application.Common.Exceptions;
using Logistics.Contracts.AiAssistant;
using Logistics.Contracts.TransportRequests;
using Logistics.Domain.Entities;
using Logistics.Infrastructure.AiAssistant;
using Logistics.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using System.Text.Json.Nodes;
using System.Text.Json;

namespace Logistics.IntegrationTests.AiAssistant;

public sealed class AiIntentWorkflowTests(AiPostgreSqlFixture fixture) : IClassFixture<AiPostgreSqlFixture>
{
    private static readonly CancellationToken None = CancellationToken.None;
    [Log36PostgreSqlFact]
    public async Task NaturalDraftRequestsPrepareThroughAdapterMcpAndServiceWithoutClassifierCall()
    {
        foreach (var text in new[] { "Tôi cần tạo 1 yêu cầu vận chuyển cho Caption", "Tạo một yêu cầu vận chuyển mới", "Lập giúp tôi yêu cầu vận chuyển", "Tôi muốn soạn hồ sơ vận chuyển", "Khong tra cuu nua, tao mot yeu cau moi" })
        {
            await using var db = fixture.Db(); var customer = await fixture.CustomerAsync(); var payload = Payload(customer);
            using var probe = new GeminiReviewProbe { Script = (_, _, _) => GeminiReviewProbe.Reply(GeminiReviewProbe.Function("prepare_request_draft", new() { ["payload"] = payload.DeepClone() })) };
            var service = fixture.Service(db, probe); var c = await service.StartAsync(new(), None);
            c = await service.ChatAsync(c.Id, new(Guid.NewGuid(), c.Version, text), None);
            Assert.NotNull(c.Proposal); Assert.Equal("AwaitingLocation", c.Turns[^1].Details!.StopReason);
            Assert.Equal(1, probe.LogicalCalls); Assert.Single(probe.Attempts); Assert.Equal(1, c.Turns[^1].Details!.ToolCalls);
            Assert.Null(c.Proposal.RequestId);
        }
    }
    [Log36PostgreSqlFact]
    public async Task SocialWeatherOutOfScopeAndAmbiguousMessagesAllReachModelAndReplayDoesNotCallAgain()
    {
        var samples = new (string Input, string Answer)[]
        {
            ("hello thời tiết hôm nay thế nào", "Xin chào, mình không có dữ liệu thời tiết trực tiếp."),
            ("Xin chào", "Chào bạn!"),
            ("Giúp tôi tạo tài khoản mới", "Mình có thể hỗ trợ tra cứu và soạn yêu cầu vận chuyển."),
            ("Chỗ đó thì sao?", "Bạn muốn hỏi về địa điểm nào?"),
            ("Đừng tạo yêu cầu, chỉ giải thích giúp tôi", "Bạn muốn mình giải thích phần nào?")
        };
        foreach (var (input, answer) in samples)
        {
            await using var db = fixture.Db();
            using var probe = new GeminiReviewProbe { Script = (_, _, _) => GeminiReviewProbe.Reply(GeminiReviewProbe.Say(answer)) };
            var service = fixture.Service(db, probe); var c = await service.StartAsync(new(), None);
            var message = new AiChatInput(Guid.NewGuid(), c.Version, input);
            c = await service.ChatAsync(c.Id, message, None);
            Assert.Equal(answer, Assert.Single(c.Turns).Answer);
            Assert.Contains(input, probe.Bodies.Single()["contents"]!.AsArray().Last()!["parts"]![0]!["text"]!.GetValue<string>());
            Assert.Null(c.Proposal); Assert.Empty(c.Cards!);
            Assert.Equal("Completed", c.Turns[^1].Details!.StopReason);
            Assert.Equal(0, c.Turns[^1].Details!.ToolCalls);
            c = await service.ChatAsync(c.Id, message, None);
            Assert.Single(c.Turns); Assert.Equal(1, probe.LogicalCalls); Assert.Single(probe.Attempts);
        }
    }
    [Log36PostgreSqlFact]
    public async Task DraftLookupResumeAndWeightEditKeepCustomerAndInvalidateOnlyChangedProposal()
    {
        await using var db = fixture.Db(); var a = await fixture.CustomerAsync(); var b = await fixture.CustomerAsync();
        var code = await db.Customers.Where(x => x.Id == b).Select(x => x.CustomerCode).SingleAsync();
        using var probe = new GeminiReviewProbe(); var service = fixture.Service(db, probe); var c = await service.StartAsync(new(), None);
        var payload = Payload(a); c = await service.EditAsync(c.Id, new(0, Read(payload)), None);
        var old = c.Proposal!; var oldCard = c.Cards!.Single(k => k.Kind == "DraftConfirmation");
        probe.Script = (round, _, _) => GeminiReviewProbe.Reply(round == 1 ? GeminiReviewProbe.Function("search_customers", new() { ["query"] = code }) : GeminiReviewProbe.Say("Thông tin khách đang xem."));
        c = await service.ChatAsync(c.Id, new(Guid.NewGuid(), c.Version, "Xem thông tin khách khác"), None);
        Assert.Equal(a, c.Proposal!.Payload.CustomerId); Assert.Equal(old.Version, c.Proposal.Version); Assert.Equal(old.Fingerprint, c.Proposal.Fingerprint);
        Assert.Contains(c.Cards!, k => k.Id == oldCard.Id); Assert.Equal(b, (await Workflow(db, c.Id)).ViewedCustomerId);
        probe.Script = (_, _, _) => GeminiReviewProbe.Reply(GeminiReviewProbe.Function("prepare_request_draft", new() { ["payload"] = payload.DeepClone() }));
        c = await service.ChatAsync(c.Id, new(Guid.NewGuid(), c.Version, "Tiếp tục đề xuất lúc nãy"), None);
        Assert.Equal(old.Version, c.Proposal!.Version); Assert.Equal(old.Fingerprint, c.Proposal.Fingerprint);
        payload["cargoLots"]![0]!["weightKg"] = 700;
        c = await service.ChatAsync(c.Id, new(Guid.NewGuid(), c.Version, "Đổi khối lượng thành 700 kg"), None);
        Assert.Equal(old.Version + 1, c.Proposal!.Version); Assert.NotEqual(old.Fingerprint, c.Proposal.Fingerprint);
        Assert.Equal(a, c.Proposal.Payload.CustomerId); Assert.Equal(700, c.Proposal.Payload.CargoLots[0].WeightKg);
        Assert.Equal("Invalidated", c.Cards!.Single(k => k.Id == oldCard.Id).Status);
        await Assert.ThrowsAsync<ConflictException>(() => service.ConfirmAsync(c.Id, new(Guid.NewGuid(), old.Id, old.Version, old.Fingerprint, oldCard.Id), None));
        Assert.Null(c.Proposal.RequestId); Assert.Equal(4, probe.LogicalCalls); Assert.Equal(4, probe.Attempts.Count);
    }
    [Log36PostgreSqlFact]
    public async Task ANewMessageSupersedesOldDraftChoiceWithoutResettingProposal()
    {
        await using var db = fixture.Db(); var a = await fixture.CustomerAsync(); var b = await fixture.CustomerAsync();
        var code = await db.Customers.Where(x => x.Id == b).Select(x => x.CustomerCode).SingleAsync();
        using var probe = new GeminiReviewProbe { Script = (_, _, _) => GeminiReviewProbe.Reply(
            GeminiReviewProbe.Function("search_customers", new() { ["query"] = code, ["purpose"] = "ChangeDraftCustomer" })) };
        var service = fixture.Service(db, probe); var c = await service.StartAsync(new(), None);
        c = await service.EditAsync(c.Id, new(0, Read(Payload(a))), None); var old = c.Proposal!;
        c = await service.ChatAsync(c.Id, new(Guid.NewGuid(), c.Version, "Đổi khách cho đề xuất"), None);
        var card = c.Cards!.Single(k => k.Kind == "CustomerChoice");
        probe.Script = (round, _, _) => GeminiReviewProbe.Reply(round == 2
            ? GeminiReviewProbe.Function("search_customers", new() { ["query"] = code })
            : GeminiReviewProbe.Say("Thông tin khách đang xem."));
        c = await service.ChatAsync(c.Id, new(Guid.NewGuid(), c.Version, "Đừng đổi khách, chỉ xem thông tin khách khác"), None);
        Assert.Equal(old.Fingerprint, c.Proposal!.Fingerprint); Assert.Equal(a, c.Proposal.Payload.CustomerId);
        Assert.Equal("Invalidated", c.Cards!.Single(k => k.Id == card.Id).Status);
        await Assert.ThrowsAsync<ConflictException>(() => service.ActOnCardAsync(c.Id, card.Id, new(Guid.NewGuid(), "SelectCustomer", b), None));
        Assert.Null(c.Proposal.RequestId);
    }
    [Log36PostgreSqlFact]
    public async Task ExplicitCustomerChangeUsesNewChoiceAndReplayStillDoesNotStartModelAgain()
    {
        await using var db = fixture.Db(); var a = await fixture.CustomerAsync(); var b = await fixture.CustomerAsync();
        var code = await db.Customers.Where(x => x.Id == b).Select(x => x.CustomerCode).SingleAsync();
        using var probe = new GeminiReviewProbe { Script = (_, _, _) => GeminiReviewProbe.Reply(GeminiReviewProbe.Function("search_customers", new() { ["query"] = code, ["purpose"] = "ChangeDraftCustomer" })) };
        var service = fixture.Service(db, probe); var c = await service.StartAsync(new(), None); c = await service.EditAsync(c.Id, new(0, Read(Payload(a))), None);
        c = await service.ChatAsync(c.Id, new(Guid.NewGuid(), c.Version, "Thay giúp tôi khách hàng cho đề xuất"), None);
        Assert.Equal(a, c.Proposal!.Payload.CustomerId); var card = c.Cards!.Single(k => k.Kind == "CustomerChoice" && k.Status == "Pending");
        var action = new AiCardAction(Guid.NewGuid(), "SelectCustomer", b); c = await service.ActOnCardAsync(c.Id, card.Id, action, None);
        Assert.Equal(b, c.Proposal!.Payload.CustomerId);
        await service.ActOnCardAsync(c.Id, card.Id, action, None); Assert.Equal(1, probe.LogicalCalls); Assert.Single(probe.Attempts); Assert.Single(c.Turns);
        Assert.Null(c.Proposal.RequestId);
    }
    [Log36PostgreSqlFact]
    public async Task YesAfterRetiredBackendQuestionDoesNotInheritTheDraftIntent()
    {
        await using var db = fixture.Db();
        using var probe = new GeminiReviewProbe { Script = (_, _, body) =>
        {
            Assert.DoesNotContain("câu hỏi soạn cũ", body["contents"]!.ToJsonString());
            Assert.DoesNotContain("pendingIntent", body["contents"]!.ToJsonString());
            return GeminiReviewProbe.Reply(GeminiReviewProbe.Say("Bạn muốn tiếp tục nội dung nào?"));
        }};
        var service = fixture.Service(db, probe); var c = await service.StartAsync(new(), None);
        var saved = await db.Set<AiConversation>().SingleAsync(x => x.Id == c.Id);
        saved.Workflow = """{"goal":"Clarify","pendingIntent":"NewDraft","changeCustomer":false}""";
        db.Set<AiTurn>().Add(new() { Id = Guid.NewGuid(), ClientMessageId = Guid.NewGuid(), ConversationId = c.Id, Sequence = 1,
            Status = "Waiting", UserText = "hello thời tiết hôm nay thế nào", Answer = "câu hỏi soạn cũ", CreatedAt = DateTimeOffset.UtcNow,
            Invocations = """[{"kind":"Turn","name":"Assistant","outcome":"Waiting","durationMs":0,"code":"IntentClarificationRequired"}]""" });
        await db.SaveChangesAsync();
        c = await service.ChatAsync(c.Id, new(Guid.NewGuid(), c.Version, "Có"), None);
        Assert.Equal(2, c.Turns.Count); Assert.Equal("câu hỏi soạn cũ", c.Turns[0].Answer);
        Assert.Equal("Bạn muốn tiếp tục nội dung nào?", c.Turns[1].Answer);
        Assert.Null(c.Proposal); Assert.Empty(c.Cards!); Assert.Equal(1, probe.LogicalCalls);
    }
    private static JsonObject Payload(long customer)
    {
        var node = Logistics.Infrastructure.AiAssistant.Mcp.AiProposalToolInput.ModelPayload(AiPostgreSqlFixture.Payload(customer, confirmed: false));
        node["requestedPickupAt"] = DateTimeOffset.UtcNow.AddDays(2); node["requestedDeliveryAt"] = DateTimeOffset.UtcNow.AddDays(2).AddHours(4); return node;
    }
    private static CreateTransportRequestDraftRequest Read(JsonObject value) => AiJson.Read<CreateTransportRequestDraftRequest>(value.ToJsonString());
    private static async Task<AiWorkflow> Workflow(Logistics.Infrastructure.Persistence.LogisticsDbContext db, Guid id)
        => AiWorkflow.Read((await db.Set<AiConversation>().AsNoTracking().SingleAsync(c => c.Id == id)).Workflow);
}

public sealed class GeminiServiceWorkflowTests(AiPostgreSqlFixture fixture) : IClassFixture<AiPostgreSqlFixture>
{
    private static readonly CancellationToken None = CancellationToken.None;
    [Log36PostgreSqlFact]
    public async Task DirectServiceGreetingAndEmptyRequestAreOneTurnEach()
    {
        foreach (var text in new[] { "Xin chào", "Soạn yêu cầu vận chuyển mới" })
        {
            await using var db = fixture.Db(); using var probe = new GeminiReviewProbe();
            var service = fixture.Service(db, probe); var c = await service.StartAsync(new(), None);
            c = await service.ChatAsync(c.Id, new(Guid.NewGuid(), c.Version, text), None);
            Assert.Single(c.Turns); Assert.Single(probe.Attempts); Assert.Empty(c.Cards!);
            Assert.Equal(1, c.Turns[0].Details!.HttpAttempts);
            Assert.True(c.Turns[0].Details!.UsageComplete);
            await Records(db, probe, c.Id);
        }
    }
    [Log36PostgreSqlFact]
    public async Task LookupOnlyReturnsCurrentDetailsWithoutChoiceOrDraft()
    {
        await using var db = fixture.Db(); var customer = await fixture.CustomerAsync(); var code = await Code(db, customer);
        using var probe = new GeminiReviewProbe { Script = (round, _, body) =>
        {
            if (round % 2 == 1) return GeminiReviewProbe.Reply(GeminiReviewProbe.Function("search_customers", new() { ["query"] = code }));
            var output = body["contents"]!.AsArray().Last()!["parts"]![0]!["functionResponse"]!["response"]!;
            Assert.Equal(code, output["customers"]![0]!["code"]!.GetValue<string>());
            Assert.Equal("0901234567", output["details"]!["phone"]!.GetValue<string>());
            return GeminiReviewProbe.Reply(GeminiReviewProbe.Say("Thông tin khách mẫu."));
        }};
        var service = fixture.Service(db, probe); var c = await service.StartAsync(new(), None);
        c = await service.ChatAsync(c.Id, new(Guid.NewGuid(), c.Version, "cho tôi thông tin khách hàng " + code), None);
        Assert.Empty(c.Cards!); Assert.Null(c.Proposal); Assert.Equal(2, probe.LogicalCalls);
        await Records(db, probe, c.Id);
        c = await service.ChatAsync(c.Id, new(Guid.NewGuid(), c.Version, "Hỏi thêm về khách đó"), None);
        Assert.Equal("Completed", c.Turns[^1].Details!.StopReason); Assert.Empty(c.Cards!); Assert.Null(c.Proposal);
        Assert.Equal(2, c.Turns[^1].Details!.ModelCalls); Assert.Equal(1, c.Turns[^1].Details!.ToolCalls);
    }
    [Log36PostgreSqlFact]
    public async Task DraftChoiceWaitsAndResumesOnceWithSelectedCustomerAndOriginalFacts()
    {
        await using var db = fixture.Db(); var customer = await fixture.CustomerAsync(); var code = await Code(db, customer);
        using var probe = new GeminiReviewProbe { Script = (round, _, _) => GeminiReviewProbe.Reply(round == 1
            ? GeminiReviewProbe.Function("search_customers", new() { ["query"] = code, ["purpose"] = "SelectForDraft" }) : GeminiReviewProbe.Say("Bạn bổ sung dữ kiện còn thiếu.")) };
        var service = fixture.Service(db, probe); var c = await service.StartAsync(new(), None);
        c = await service.ChatAsync(c.Id, new(Guid.NewGuid(), c.Version, "Soạn yêu cầu cho khách, 500 kg, lấy Quận 1, giao Quận 7"), None);
        Assert.Equal("Waiting", c.Turns[^1].Status); Assert.Equal("AwaitingCustomer", c.Turns[^1].Details!.StopReason); Assert.False(c.IsProcessing);
        Assert.Equal(1, probe.LogicalCalls); var card = Assert.Single(c.Cards!);
        var action = new AiCardAction(Guid.NewGuid(), "SelectCustomer", customer);
        c = await service.ActOnCardAsync(c.Id, card.Id, action, None);
        Assert.Equal(2, c.Turns.Count); Assert.Equal(2, probe.LogicalCalls); Assert.Null(c.Proposal);
        Assert.Equal(action.CommandKey, c.Turns[^1].Details!.ActionId); Assert.Equal(c.Turns[0].Id, c.Turns[^1].Details!.ParentTurnId);
        Assert.Contains(code, probe.Bodies[^1]["contents"]!.ToJsonString()); Assert.Contains("500", probe.Bodies[^1]["contents"]!.ToJsonString());
        var reopened = await service.GetAsync(c.Id, None); Assert.Equal("Completed", reopened.Cards![0].Status);
        await service.ActOnCardAsync(c.Id, card.Id, action, None); Assert.Equal(2, probe.LogicalCalls);
        await Records(db, probe, c.Id);
        c = await service.ChatAsync(c.Id, new(Guid.NewGuid(), c.Version, "Giữ khách vừa chọn, cần thêm gì?"), None);
        Assert.Equal(3, probe.LogicalCalls); await Records(db, probe, c.Id);
        var before = probe.LogicalCalls;
        probe.Script = (round, _, _) => GeminiReviewProbe.Reply(round == before + 1
            ? GeminiReviewProbe.Function("search_customers", new() { ["query"] = code, ["purpose"] = "SelectForDraft" }) : GeminiReviewProbe.Say("Giữ khách hiện hành."));
        c = await service.ChatAsync(c.Id, new(Guid.NewGuid(), c.Version, "Tiếp tục soạn với khách hiện tại"), None);
        Assert.Single(c.Cards!); Assert.DoesNotContain(c.Cards!, x => x.Status == "Pending");
        Assert.Equal("Completed", c.Turns[^1].Details!.StopReason);
        Assert.Equal(2, c.Turns[^1].Details!.ModelCalls);
        await Records(db, probe, c.Id);
    }
    [Log36PostgreSqlFact]
    public async Task LookupClarificationNeverChangesDraftCustomerAndExplicitChangeNeedsItsOwnChoice()
    {
        await using var db = fixture.Db(); var a = await fixture.CustomerAsync(); var b = await fixture.CustomerAsync(); var code = await Code(db, b);
        var name = "Lookup-" + Guid.NewGuid().ToString("N")[..10];
        await db.Database.ExecuteSqlInterpolatedAsync($"UPDATE customers SET customer_name={name} WHERE customer_id={a} OR customer_id={b}");
        using var probe = new GeminiReviewProbe(); var service = fixture.Service(db, probe); var c = await service.StartAsync(new(), None);
        c = await service.EditAsync(c.Id, new(0, AiPostgreSqlFixture.Payload(a, confirmed: false)), None); var version = c.Proposal!.Version;
        probe.Script = (round, _, _) => GeminiReviewProbe.Reply(round == 1
            ? GeminiReviewProbe.Function("search_customers", new() { ["query"] = name, ["purpose"] = "ClarifyLookup" }) : GeminiReviewProbe.Say("Thông tin khách đang xem."));
        c = await service.ChatAsync(c.Id, new(Guid.NewGuid(), c.Version, "Tra cứu thông tin khách khác, không soạn yêu cầu"), None);
        var lookup = c.Cards!.Single(k => k.Kind == "CustomerChoice" && k.Status == "Pending"); Assert.Equal("Lookup", lookup.Data.Purpose);
        c = await service.ActOnCardAsync(c.Id, lookup.Id, new(Guid.NewGuid(), "SelectCustomer", b), None);
        Assert.Equal(a, c.Proposal!.Payload.CustomerId); Assert.Equal(version, c.Proposal.Version);
        var saved = await db.Set<AiConversation>().AsNoTracking().SingleAsync(x => x.Id == c.Id);
        Assert.Equal(a, saved.SelectedCustomerId); Assert.Equal(b, AiWorkflow.Read(saved.Workflow).ViewedCustomerId);
        var before = probe.LogicalCalls;
        probe.Script = (_, _, _) => GeminiReviewProbe.Reply(GeminiReviewProbe.Function("search_customers", new() { ["query"] = code, ["purpose"] = "ChangeDraftCustomer" }));
        c = await service.ChatAsync(c.Id, new(Guid.NewGuid(), c.Version, "Đổi khách cho đề xuất đang soạn"), None);
        var selection = c.Cards!.Single(k => k.Kind == "CustomerChoice" && k.Status == "Pending");
        var command = new AiCardAction(Guid.NewGuid(), "SelectCustomer", b);
        c = await service.ActOnCardAsync(c.Id, selection.Id, command, None);
        Assert.Equal(b, c.Proposal!.Payload.CustomerId); Assert.Equal(before + 1, probe.LogicalCalls);
        await service.ActOnCardAsync(c.Id, selection.Id, command, None); Assert.Equal(before + 1, probe.LogicalCalls);
        await Records(db, probe, c.Id);
    }
    [Log36PostgreSqlFact]
    public async Task MissingMapWaitsAndIdenticalPreparePreservesVersionAndCards()
    {
        await using var db = fixture.Db(); var customer = await fixture.CustomerAsync(); var payload = Payload(customer);
        using var probe = new GeminiReviewProbe { Script = (_, _, _) => GeminiReviewProbe.Reply(GeminiReviewProbe.Function("prepare_request_draft", new() { ["payload"] = payload.DeepClone() })) };
        var service = fixture.Service(db, probe); var c = await service.StartAsync(new(), None);
        c = await service.ChatAsync(c.Id, new(Guid.NewGuid(), c.Version, "Soạn yêu cầu với đủ dữ kiện, chưa xác nhận vị trí"), None);
        Assert.Equal("Waiting", c.Turns[^1].Status); Assert.Equal("AwaitingLocation", c.Turns[^1].Details!.StopReason);
        var version = c.Proposal!.Version; var cards = c.Cards!.Select(k => k.Id).ToArray();
        Assert.Equal(3, cards.Length); Assert.Equal(1, probe.LogicalCalls);
        await Records(db, probe, c.Id);
        c = await service.ChatAsync(c.Id, new(Guid.NewGuid(), c.Version, "Giữ đề xuất đang soạn như vậy"), None);
        Assert.Equal(version, c.Proposal!.Version); Assert.Equal(cards, c.Cards!.Select(k => k.Id)); Assert.Equal(2, probe.LogicalCalls);
        Assert.Null(c.Proposal.RequestId); await Records(db, probe, c.Id);
    }
    [Log36PostgreSqlFact]
    public async Task BatchStopsAtChoiceAndContinuationFailureKeepsTheSelectionAndIsNotReplayed()
    {
        await using var db = fixture.Db(); var customer = await fixture.CustomerAsync(); var code = await Code(db, customer); var payload = Payload(customer);
        var parts = GeminiReviewProbe.Function("search_customers", new() { ["query"] = code, ["purpose"] = "SelectForDraft" });
        parts["parts"]!.AsArray().Add(GeminiReviewProbe.Function("prepare_request_draft", new() { ["payload"] = payload })["parts"]![0]!.DeepClone());
        parts["parts"]!.AsArray().Add(GeminiReviewProbe.Function("preview_transport_plan", new())["parts"]![0]!.DeepClone());
        using var probe = new GeminiReviewProbe { Script = (_, _, _) => GeminiReviewProbe.Reply(parts.DeepClone().AsObject()) };
        var service = fixture.Service(db, probe); var c = await service.StartAsync(new(), None);
        c = await service.ChatAsync(c.Id, new(Guid.NewGuid(), c.Version, "Tìm khách để soạn nháp"), None);
        Assert.Null(c.Proposal); Assert.Equal(1, c.Turns[^1].Details!.ToolCalls);
        await Records(db, probe, c.Id); Assert.Equal(2, probe.Records.Count(i => i.Kind == "ToolSkipped"));
        var card = Assert.Single(c.Cards!); var command = new AiCardAction(Guid.NewGuid(), "SelectCustomer", customer);
        probe.Script = (_, _, _) => GeminiReviewProbe.Reply(GeminiReviewProbe.Function("prepare_request_draft", new() { ["payload"] = payload.DeepClone() }));
        c = await service.ActOnCardAsync(c.Id, card.Id, command, None);
        Assert.Equal("Waiting", c.Turns[^1].Status); Assert.Equal("AwaitingLocation", c.Turns[^1].Details!.StopReason);
        Assert.Equal(customer, c.Cards!.Single(k => k.Id == card.Id).SelectedCustomerId); Assert.Equal(1, c.Proposal!.Version);
        Assert.Equal(2, c.Turns.Count); var calls = probe.LogicalCalls;
        await service.ActOnCardAsync(c.Id, card.Id, command, None); Assert.Equal(calls, probe.LogicalCalls);
        await Records(db, probe, c.Id);
    }
    [Log36PostgreSqlFact]
    public async Task ProviderFailureAfterSelectionKeepsChoiceAndActionReplayDoesNotRetryGeneration()
    {
        await using var db = fixture.Db(); var customer = await fixture.CustomerAsync(); var code = await Code(db, customer);
        using var probe = new GeminiReviewProbe { Script = (_, _, _) => GeminiReviewProbe.Reply(GeminiReviewProbe.Function("search_customers",
            new() { ["query"] = code, ["purpose"] = "SelectForDraft" })) };
        var service = fixture.Service(db, probe); var c = await service.StartAsync(new(), None);
        c = await service.ChatAsync(c.Id, new(Guid.NewGuid(), c.Version, "Soạn yêu cầu cho khách"), None);
        var card = Assert.Single(c.Cards!); var command = new AiCardAction(Guid.NewGuid(), "SelectCustomer", customer);
        probe.Script = (_, _, _) => GeminiReviewProbe.Status(503);
        c = await service.ActOnCardAsync(c.Id, card.Id, command, None);
        Assert.Equal("ProviderUnavailable", c.Turns[^1].ErrorCode); Assert.Equal(customer, c.Cards!.Single(k => k.Id == card.Id).SelectedCustomerId);
        Assert.Equal(command.CommandKey, c.Turns[^1].Details!.ActionId); Assert.Equal(2, c.Turns[^1].Details!.HttpAttempts);
        await service.ActOnCardAsync(c.Id, card.Id, command, None); Assert.Equal(2, probe.LogicalCalls);
        await Records(db, probe, c.Id);
    }
    [Log36PostgreSqlFact]
    public async Task UniqueLookupDoesNotForceAChoiceEvenIfModelAsksForClarification()
    {
        await using var db = fixture.Db(); var customer = await fixture.CustomerAsync(); var code = await Code(db, customer);
        using var probe = new GeminiReviewProbe { Script = (round, _, _) => GeminiReviewProbe.Reply(round == 1
            ? GeminiReviewProbe.Function("search_customers", new() { ["query"] = code, ["purpose"] = "ClarifyLookup" }) : GeminiReviewProbe.Say("Thông tin khách mẫu.")) };
        var service = fixture.Service(db, probe); var c = await service.StartAsync(new(), None);
        c = await service.ChatAsync(c.Id, new(Guid.NewGuid(), c.Version, "Kiểm tra thông tin khách"), None);
        Assert.Empty(c.Cards!); Assert.Null(c.Proposal); Assert.Equal("Completed", c.Turns[^1].Status);
    }
    [Log36PostgreSqlFact]
    public async Task ViewingACustomerCannotBecomeDraftSelectionWithoutANewExplicitChoice()
    {
        await using var db = fixture.Db(); var customer = await fixture.CustomerAsync(); var code = await Code(db, customer); var payload = Payload(customer);
        using var probe = new GeminiReviewProbe { Script = (round, _, _) => GeminiReviewProbe.Reply(round switch
        {
            1 => GeminiReviewProbe.Function("search_customers", new() { ["query"] = code }),
            2 => GeminiReviewProbe.Say("Thông tin khách đang xem."),
            _ => GeminiReviewProbe.Function("prepare_request_draft", new() { ["payload"] = payload.DeepClone() })
        }) };
        var service = fixture.Service(db, probe); var c = await service.StartAsync(new(), None);
        c = await service.ChatAsync(c.Id, new(Guid.NewGuid(), c.Version, "Kiểm tra thông tin khách"), None);
        Assert.Empty(c.Cards!); Assert.Null(c.Proposal);
        c = await service.ChatAsync(c.Id, new(Guid.NewGuid(), c.Version, "Bây giờ soạn yêu cầu vận chuyển"), None);
        Assert.Null(c.Proposal); var card = Assert.Single(c.Cards!); Assert.Equal("Draft", card.Data.Purpose);
        Assert.Equal("AwaitingCustomer", c.Turns[^1].Details!.StopReason);
        var state = await db.Set<AiConversation>().AsNoTracking().SingleAsync(x => x.Id == c.Id);
        Assert.Null(state.SelectedCustomerId); Assert.Equal(customer, AiWorkflow.Read(state.Workflow).ViewedCustomerId);
    }
    [Log36PostgreSqlFact]
    public async Task CheckpointIsVisibleDuringProviderWaitAndCancellationPersistsAttempt()
    {
        await using var db = fixture.Db(); using var probe = new GeminiReviewProbe(); using var cancellation = new CancellationTokenSource();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        probe.BeforeAttempt = async (_, _, ct) => { entered.SetResult(); await Task.Delay(Timeout.InfiniteTimeSpan, ct); };
        var service = fixture.Service(db, probe); var c = await service.StartAsync(new(), None);
        var pending = service.ChatAsync(c.Id, new(Guid.NewGuid(), c.Version, "Xin chào"), cancellation.Token);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
        await using var read = fixture.Db(); var persistedStart = false; var until = DateTime.UtcNow.AddSeconds(5);
        while (DateTime.UtcNow < until)
        {
            var turn = await read.Set<AiTurn>().AsNoTracking().SingleAsync(t => t.ConversationId == c.Id);
            persistedStart = AiJson.Read<List<AiInvocation>>(turn.Invocations).Any(i => i.Kind == "HttpStart");
            if (persistedStart) break; await Task.Delay(20);
        }
        cancellation.Cancel(); c = await pending;
        Assert.True(persistedStart); Assert.Equal("Cancelled", c.Turns[0].ErrorCode);
        Assert.Equal(1, c.Turns[0].Details!.HttpAttempts); Assert.Single(c.Turns[0].Details!.Attempts);
        Assert.False(c.IsProcessing); await Records(db, probe, c.Id);
    }
    [Log36PostgreSqlFact]
    public async Task ConcurrentReplayPollAndLostResponseDoNotCreateExtraTurns()
    {
        await using var db = fixture.Db(); using var probe = new GeminiReviewProbe();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously); var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        probe.BeforeAttempt = async (_, _, ct) => { entered.TrySetResult(); await release.Task.WaitAsync(ct); };
        var service = fixture.Service(db, probe); var c = await service.StartAsync(new(), None); var message = new AiChatInput(Guid.NewGuid(), c.Version, "Xin chào");
        var running = service.ChatAsync(c.Id, message, None); await entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
        await using var otherDb = fixture.Db(); var other = fixture.Service(otherDb, probe);
        var same = await other.ChatAsync(c.Id, message, None); Assert.True(same.IsProcessing); Assert.Single(same.Turns);
        for (var i = 0; i < 10; i++) Assert.Single((await other.GetAsync(c.Id, None)).Turns);
        Assert.Equal(1, probe.LogicalCalls); release.SetResult(); _ = await running;
        c = await other.ChatAsync(c.Id, message, None); Assert.Single(c.Turns); Assert.Equal(1, probe.LogicalCalls);
        await Records(db, probe, c.Id);
    }
    [Log36PostgreSqlFact]
    public async Task FailedAttemptsArePersistedAndExplicitNewMessageIsTheOnlyRetryThatAddsATurn()
    {
        await using var db = fixture.Db(); using var probe = new GeminiReviewProbe { Script = (_, _, _) => GeminiReviewProbe.Status(503) };
        var service = fixture.Service(db, probe); var c = await service.StartAsync(new(), None); var message = new AiChatInput(Guid.NewGuid(), c.Version, "Xin chào");
        c = await service.ChatAsync(c.Id, message, None); Assert.Equal("ProviderUnavailable", c.Turns[0].ErrorCode);
        Assert.Equal(1, c.Turns[0].Details!.ModelCalls); Assert.Equal(2, c.Turns[0].Details!.HttpAttempts); Assert.Equal(1, c.Turns[0].Details!.Retries);
        Assert.False(c.Turns[0].Details!.UsageComplete); Assert.Null(c.Turns[0].Details!.InputTokens);
        await Records(db, probe, c.Id); Assert.Single(probe.Records, i => i.Kind == "Model" && i.Outcome == "Failed");
        c = await service.ChatAsync(c.Id, message, None); Assert.Equal(1, probe.LogicalCalls);
        probe.Script = (_, _, _) => GeminiReviewProbe.Reply(GeminiReviewProbe.Say("Đã phục hồi."));
        c = await service.ChatAsync(c.Id, new(Guid.NewGuid(), c.Version, message.Text), None);
        Assert.Equal(2, c.Turns.Count); Assert.Equal(2, probe.LogicalCalls); await Records(db, probe, c.Id);
    }
    [Log36PostgreSqlFact]
    public async Task RealSourceChangeAllowsSameSearchAgainAndRevalidationInvalidatesOldProposal()
    {
        await using var db = fixture.Db(); var customer = await fixture.CustomerAsync(); var code = await Code(db, customer);
        using var probe = new GeminiReviewProbe { Script = (round, _, _) => GeminiReviewProbe.Reply(round <= 2
            ? GeminiReviewProbe.Function("search_customers", new() { ["query"] = code }) : GeminiReviewProbe.Say("Thông tin đã thay đổi.")) };
        probe.BeforeAttempt = async (round, _, _) =>
        { if (round == 2) { await using var changed = fixture.Db(); await changed.Database.ExecuteSqlInterpolatedAsync($"UPDATE customers SET is_active=false WHERE customer_id={customer}"); } };
        var service = fixture.Service(db, probe); var c = await service.StartAsync(new(), None);
        c = await service.ChatAsync(c.Id, new(Guid.NewGuid(), c.Version, "Tra cứu khách"), None);
        Assert.Equal(2, c.Turns[^1].Details!.ToolCalls); Assert.Equal("Completed", c.Turns[^1].Details!.StopReason);
        await db.Database.ExecuteSqlInterpolatedAsync($"UPDATE customers SET is_active=true WHERE customer_id={customer}");
        var payload = AiPostgreSqlFixture.Payload(customer); c = await service.EditAsync(c.Id, new(0, payload), None); var version = c.Proposal!.Version;
        c = await service.EditAsync(c.Id, new(version, payload), None); Assert.Equal(version, c.Proposal!.Version);
        await db.Database.ExecuteSqlInterpolatedAsync($"UPDATE customers SET is_active=false WHERE customer_id={customer}");
        c = await service.EditAsync(c.Id, new(version, payload), None); Assert.Equal(version + 1, c.Proposal!.Version); Assert.False(c.Proposal.Validation.CanCreateDraft);
    }
    [Log36PostgreSqlFact]
    public async Task HistoryBudgetIsUnchangedAndUnicodeFailureStillHasTurnDiagnostics()
    {
        foreach (var unicode in new[] { false, true })
        {
            await using var db = fixture.Db(); using var probe = new GeminiReviewProbe(); var service = fixture.Service(db, probe); var c = await service.StartAsync(new(), None);
            for (var i = 1; i <= 15; i++) db.Add(new AiTurn { Id = Guid.NewGuid(), ConversationId = c.Id, ClientMessageId = Guid.NewGuid(), Sequence = i,
                UserText = new string('u', 1800), Answer = new string(unicode ? 'ế' : 'a', 6000), Status = "Completed", CreatedAt = DateTimeOffset.UtcNow });
            await db.SaveChangesAsync(); c = await service.ChatAsync(c.Id, new(Guid.NewGuid(), c.Version, "Kiểm tra dữ kiện"), None);
            Assert.Equal(unicode ? 0 : 1, probe.LogicalCalls); Assert.Equal(unicode ? "ContextLimit" : "Completed", c.Turns[^1].Details!.StopReason);
            await Records(db, probe, c.Id);
        }
    }
    private static Task<string> Code(LogisticsDbContext db, long id) => db.Customers.Where(c => c.Id == id).Select(c => c.CustomerCode).SingleAsync();
    private static JsonObject Payload(long id)
    {
        var payload = Logistics.Infrastructure.AiAssistant.Mcp.AiProposalToolInput.ModelPayload(AiPostgreSqlFixture.Payload(id, confirmed: false));
        payload["requestedPickupAt"] = DateTimeOffset.UtcNow.AddDays(2); payload["requestedDeliveryAt"] = DateTimeOffset.UtcNow.AddDays(2).AddHours(4); return payload;
    }
    private static async Task Records(LogisticsDbContext db, GeminiReviewProbe probe, Guid conversation)
    {
        var turns = await db.Set<AiTurn>().AsNoTracking().Where(t => t.ConversationId == conversation).OrderBy(t => t.Sequence).ToArrayAsync(); probe.Records.Clear();
        foreach (var turn in turns) probe.Records.AddRange(AiJson.Read<List<AiInvocation>>(turn.Invocations));
        var proposal = await db.Set<AiProposal>().AsNoTracking().Where(p => p.ConversationId == conversation).Select(p => new { p.Version, p.CreatedRequestId }).SingleOrDefaultAsync();
        probe.ProposalVersion = proposal?.Version; probe.CreatedRequests = proposal?.CreatedRequestId.HasValue == true ? 1 : 0;
        probe.CardCount = await db.Set<AiConversationCard>().CountAsync(c => c.ConversationId == conversation);
        probe.PendingCards = await db.Set<AiConversationCard>().CountAsync(c => c.ConversationId == conversation && c.Status == "Pending");
        probe.Tools.Clear(); foreach (var record in probe.Records.Where(i => i.Kind == "Tool")) probe.Tools.Add(new(record.Name, record.Fingerprint ?? "legacy", record.Code ?? record.Outcome, record.OutputBytes ?? 0));
    }
}
