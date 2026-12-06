using System.Text.Json;
using System.Text.Json.Nodes;
using Logistics.Application.Common.Exceptions;
using Logistics.Contracts.AiAssistant;
using Logistics.Contracts.TransportRequests;
using Logistics.Domain.Entities;
using Logistics.Infrastructure.AiAssistant;
using Microsoft.EntityFrameworkCore;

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
            Assert.Null(c.Proposal.RequestId); Write(text, c, probe);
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
            Write(input, c, probe);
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
        Assert.Null(c.Proposal.RequestId); Assert.Equal(4, probe.LogicalCalls); Assert.Equal(4, probe.Attempts.Count); Write("Draft → Lookup → tiếp tục → sửa 700 kg", c, probe);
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
        Assert.Null(c.Proposal.RequestId); Write("Đổi khách → phủ định và tra cứu", c, probe);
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
        Assert.Null(c.Proposal.RequestId); Write("Thay giúp tôi khách hàng cho đề xuất → chọn → replay", c, probe);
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
    private static void Write(string input, AiConversationResponse c, GeminiReviewProbe probe)
    {
        if (Environment.GetEnvironmentVariable("LOGISTICS_LOG36_INTENT_OUTPUT") is not { Length: > 0 } directory) return;
        Directory.CreateDirectory(directory); var id = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(input)))[..16];
        File.WriteAllText(Path.Combine(directory, "flow-" + id + ".json"), JsonSerializer.Serialize(new { input, turns = c.Turns.Count,
            models = probe.LogicalCalls, http = probe.Attempts.Count, tools = c.Turns.Sum(t => t.Details?.ToolCalls ?? 0),
            stop = c.Turns[^1].Details!.StopReason, version = c.Proposal?.Version, cards = c.Cards!.Count, created = c.Proposal?.RequestId.HasValue == true },
            new JsonSerializerOptions { WriteIndented = true }));
    }
}
