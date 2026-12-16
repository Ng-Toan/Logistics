using Logistics.Application.AiAssistant;
using Logistics.Infrastructure.AiAssistant.Mcp;
using Logistics.Infrastructure.AiAssistant;
using System.Text.Json.Nodes;
using System.Text.Json;

namespace Logistics.IntegrationTests.AiAssistant;

public sealed class McpProtocolTests
{
    [Fact]
    public async Task ActualSdkInitializesListsCallsAndChecksAuthorityEachTime()
    {
        var checks = 0; var called = 0; var allowed = true;
        await using var session = await new LogisticsMcpSessionFactory().OpenAsync(_ =>
        {
            checks++;
            if (!allowed) throw new Logistics.Application.Common.Exceptions.ForbiddenException("Denied");
            return Task.CompletedTask;
        }, (name, args, _) => { called++; return Task.FromResult(AiJson.Element(new { value = args.GetProperty("query").GetString() })); }, CancellationToken.None);
        var tools = await session.ListAsync(CancellationToken.None);
        Assert.Equal(11, tools.Count);
        Assert.Contains(tools, t => t.Name == "preview_handling_price");
        var result = await session.CallAsync("search_customers", AiJson.Element(new { query = "CUS" }), CancellationToken.None);
        Assert.Equal("CUS", result.GetProperty("value").GetString()); Assert.Equal(1, called);
        var invalid = await session.CallAsync("search_customers", AiJson.Element(new { query = "CUS", actorId = 1 }), CancellationToken.None);
        Assert.Equal("InvalidArguments", invalid.GetProperty("error").GetString()); Assert.Equal(1, called);
        var unknown = await session.CallAsync("run_sql", AiJson.Element(new { sql = "SELECT 1" }), CancellationToken.None);
        Assert.True(unknown.TryGetProperty("error", out _)); Assert.Equal(1, called);
        allowed = false;
        await Assert.ThrowsAnyAsync<Exception>(() => session.CallAsync("search_customers", AiJson.Element(new { query = "CUS" }), CancellationToken.None));
        Assert.Equal(1, called); Assert.True(checks >= 6);
    }

    [Fact]
    public async Task FunctionCallIdsSignaturesAndResultsSurviveRealMcpRoundTrip()
    {
        var model = new ScriptModel((round, contents) =>
        {
            if (round == 1) return JsonNode.Parse("""{"role":"model","parts":[{"thoughtSignature":"signature-1","functionCall":{"id":"call-1","name":"search_customers","args":{"query":"CUS"}}}]}""")!.AsObject();
            Assert.Equal("signature-1", contents[^2]!["parts"]![0]!["thoughtSignature"]!.GetValue<string>());
            Assert.Equal("call-1", contents[^1]!["parts"]![0]!["functionResponse"]!["id"]!.GetValue<string>());
            Assert.Equal("fixture", contents[^1]!["parts"]![0]!["functionResponse"]!["response"]!["name"]!.GetValue<string>());
            return JsonNode.Parse("""{"role":"model","parts":[{"thought":true,"text":"private reasoning"},{"text":"Bạn chọn mã khách nào?"}]}""")!.AsObject();
        });
        await using var mcp = await new LogisticsMcpSessionFactory().OpenAsync(_ => Task.CompletedTask,
            (_, _, _) => Task.FromResult(AiJson.Element(new { name = "fixture" })), CancellationToken.None);
        var result = await new AiChatOrchestrator(model).RunAsync("fixture", new JsonArray(), mcp, new(), CancellationToken.None);
        Assert.Equal("Bạn chọn mã khách nào?", result.Answer);
        Assert.Equal(3, result.Invocations.Count(i => i.Kind is "Model" or "Tool")); Assert.All(result.Invocations.Where(i => i.Kind == "Model"), i => Assert.Null(i.InputTokens));
    }

    [Fact]
    public async Task RepeatedToolCallsStopAtBoundedLimit()
    {
        var model = new ScriptModel((_, _) => JsonNode.Parse("""{"role":"model","parts":[{"functionCall":{"name":"get_request_context","args":{}}}]}""")!.AsObject());
        await using var mcp = await new LogisticsMcpSessionFactory().OpenAsync(_ => Task.CompletedTask,
            (_, _, _) => Task.FromResult(AiJson.Element(new { error = "NoRequestContext" })), CancellationToken.None);
        var result = await new AiChatOrchestrator(model).RunAsync("fixture", new JsonArray(), mcp, new() { MaxToolCalls = 2 }, CancellationToken.None);
        Assert.Equal("NoProgress", result.StopReason); Assert.Equal(2, model.Calls);
    }

    internal sealed class ScriptModel(Func<int, JsonArray, JsonObject> script) : IAiModel
    {
        public int Calls { get; private set; }
        public Task<AiModelReply> GenerateAsync(string system, JsonArray contents, IReadOnlyList<AiToolDefinition> tools, CancellationToken ct)
            => Task.FromResult(new AiModelReply(script(++Calls, contents), null, null));
    }
}

public sealed class AiPrepareContractTests
{
    private static readonly CancellationToken None = CancellationToken.None;

    [Fact]
    public async Task GeminiReceivesNumericSchemaWithNoPrivateFieldsAndAllowsIncompletePayload()
    {
        var invoked = false;
        await using var session = await new LogisticsMcpSessionFactory().OpenAsync(_ => Task.CompletedTask, (_, args, _) =>
        {
            invoked = true;
            var p = AiJson.Read<Logistics.Contracts.TransportRequests.CreateTransportRequestDraftRequest>(args.GetProperty("payload").GetRawText());
            Assert.Null(p.CustomerId);
            Assert.Null(Assert.Single(p.Stops).Latitude);
            return Task.FromResult(AiJson.Element(new { ok = true }));
        }, None);
        using var fake = new GeminiReviewProbe();
        await fake.GenerateAsync("Fixture", new(), await session.ListAsync(None), None);
        var schema = fake.Bodies.Single()["tools"]![0]!["functionDeclarations"]!.AsArray()
            .Single(t => t!["name"]!.GetValue<string>() == "prepare_request_draft")!["parametersJsonSchema"]!;
        var payload = schema["properties"]!["payload"]!["properties"]!;
        var fields = payload["stops"]!["items"]!["properties"]!;
        Assert.Equal("number", fields["latitude"]!["type"]![0]!.GetValue<string>());
        Assert.Contains("6 chữ số", fields["longitude"]!["description"]!.GetValue<string>());
        Assert.Equal("integer", payload["customerId"]!["type"]![0]!.GetValue<string>());
        Assert.Equal("date-time", payload["requestedPickupAt"]!["format"]!.GetValue<string>());
        Assert.Equal("PICKUP", fields["stopType"]!["enum"]![0]!.GetValue<string>());
        Assert.DoesNotContain("locationConfirmationToken", schema.ToJsonString());
        Assert.DoesNotContain("windowStartAt", schema.ToJsonString());
        Assert.DoesNotContain("volumeM3", schema.ToJsonString());
        Assert.Equal("number", payload["cargoLots"]!["items"]!["properties"]!["weightKg"]!["type"]![0]!.GetValue<string>());
        var args = Json("""{"payload":{"stops":[{"clientKey":"11111111-1111-4111-8111-111111111111","latitude":null}]}}""");
        Assert.True((await session.CallAsync("prepare_request_draft", args, None)).GetProperty("ok").GetBoolean());
        Assert.True(invoked);
    }

    [Theory]
    [InlineData("""{"payload":{"stops":[{"clientKey":"11111111-1111-4111-8111-111111111111","latitude":10.123456789}]}}""", "$.payload.stops[0].latitude", "DecimalPrecision")]
    [InlineData("""{"payload":{"stops":[{"clientKey":"11111111-1111-4111-8111-111111111111","locationConfirmationToken":"SYNTHETIC_PRIVATE_VALUE"}]}}""", "$.payload.stops[0].locationConfirmationToken", "UnexpectedField")]
    [InlineData("""{"payload":{"stops":[{"clientKey":" "}]}}""", "$.payload.stops[0].clientKey", "ReferenceFormat")]
    [InlineData("""{"payload":{"cargoLots":[{"weightKg":1500}]}}""", "$.payload.cargoLots[0].clientKey", "Required")]
    [InlineData("""{"payload":{"cargoLots":[{"clientKey":"11111111-1111-4111-8111-111111111111","pickupStopKey":1}]}}""", "$.payload.cargoLots[0].pickupStopKey", "Type")]
    [InlineData("""{"payload":{"cargoLots":[{"clientKey":"11111111-1111-4111-8111-111111111111","weightKg":"1.500 kg"}]}}""", "$.payload.cargoLots[0].weightKg", "Type")]
    [InlineData("""{"payload":{"stops":[{"clientKey":"11111111-1111-4111-8111-111111111111","stopType":"Pickup"}]}}""", "$.payload.stops[0].stopType", "Enum")]
    [InlineData("""{"payload":{"stops":[{"clientKey":"11111111-1111-4111-8111-111111111111","handlingProvider":"OTHER"}]}}""", "$.payload.stops[0].handlingProvider", "Enum")]
    [InlineData("""{"payload":{"stops":[{"clientKey":"11111111-1111-4111-8111-111111111111","handlingProvider":123}]}}""", "$.payload.stops[0].handlingProvider", "Type")]
    [InlineData("""{"payload":{"requestedPickupAt":"2026-12-08T08:00:00"}}""", "$.payload.requestedPickupAt", "Format")]
    [InlineData("""{"payload":{"sourceType":"Excel"}}""", "$.payload.sourceType", "Enum")]
    [InlineData("""{"payload":{"stops":null}}""", "$.payload.stops", "Type")]
    [InlineData("""{"payload":{"SYNTHETIC_PRIVATE_FIELD":"SYNTHETIC_PRIVATE_VALUE"}}""", "$.payload", "UnexpectedField")]
    public async Task McpReportsSafePathAndConstraintBeforeTheHandler(string json, string path, string kind)
    {
        await using var session = await new LogisticsMcpSessionFactory().OpenAsync(_ => Task.CompletedTask,
            (_, _, _) => throw new InvalidOperationException("Invalid arguments reached the handler."), None);
        var result = await session.CallAsync("prepare_request_draft", Json(json), None);
        Assert.Equal("InvalidArguments", result.GetProperty("error").GetString());
        var issue = result.GetProperty("argumentIssue");
        Assert.Equal(path, issue.GetProperty("path").GetString());
        Assert.Equal(kind, issue.GetProperty("kind").GetString());
        Assert.NotEmpty(issue.GetProperty("expected").GetString()!);
        Assert.DoesNotContain("SYNTHETIC_PRIVATE", result.GetRawText());
        Assert.DoesNotContain("10.123456789", result.GetRawText());
    }

    [Fact]
    public async Task ChangedValuesWithSameArgumentFailureStopAfterOneRepairOpportunity()
    {
        await using var session = await new LogisticsMcpSessionFactory().OpenAsync(_ => Task.CompletedTask,
            (_, _, _) => throw new InvalidOperationException("Invalid arguments reached the handler."), None);
        using var fake = new GeminiReviewProbe { Script = (round, _, body) =>
        {
            if (round > 1) Assert.Contains("$.payload.stops[0].latitude", body["contents"]!.ToJsonString());
            var stop = new JsonObject { ["clientKey"] = "11111111-1111-4111-8111-111111111111", ["latitude"] = 10.1234569m + round / 100000000m };
            return GeminiReviewProbe.Reply(GeminiReviewProbe.Function("prepare_request_draft",
                new() { ["payload"] = new JsonObject { ["stops"] = new JsonArray(stop) } }));
        }};
        var turn = await new AiChatOrchestrator(fake).RunAsync("Fixture", new(), session, new(), None);
        Assert.Equal("NoProgress", turn.StopReason);
        Assert.Equal(2, fake.LogicalCalls);
        Assert.Equal(2, fake.Attempts.Count);
        var failures = turn.Invocations.Where(i => i.Kind == "Tool").ToArray();
        Assert.Equal(2, failures.Length);
        Assert.All(failures, failed =>
        {
            Assert.Equal("InvalidArguments", failed.Code);
            Assert.Equal("$.payload.stops[0].latitude", failed.ArgumentIssue!.Path);
        });
    }

    [Fact]
    public async Task HandlerFailureHasItsOwnOutcome()
    {
        await using var session = await new LogisticsMcpSessionFactory().OpenAsync(_ => Task.CompletedTask,
            (_, _, _) => throw new JsonException("SYNTHETIC_SERVER_EXCEPTION_DETAIL"), None);
        var result = await session.CallAsync("prepare_request_draft", Json("""{"payload":{}}"""), None);
        Assert.Equal("ToolFailed", result.GetProperty("error").GetString());
        Assert.DoesNotContain("SYNTHETIC_SERVER_EXCEPTION_DETAIL", result.GetRawText());
    }

    [Theory]
    [InlineData("Với thể tích 4 m³, cần kiểm tra sức chở của xe.")]
    [InlineData("Yêu cầu REQ-000012 đã được tạo ngày 08/12.")]
    [InlineData("Bạn muốn đổi giờ lấy sang lúc nào?")]
    [InlineData("Nếu tạo yêu cầu thì cần kiểm tra thông tin khách trước.")]
    [InlineData("Nếu bản nháp đã được tạo thì bạn có thể kiểm tra lại địa chỉ.")]
    [InlineData("Chưa tạo được yêu cầu. Bạn xác nhận địa chỉ lấy giúp mình nhé.")]
    [InlineData("Bạn nói “Đề xuất đã được tạo.” Mình sẽ kiểm tra lại.")]
    [InlineData("Cách tạo nháp là mở màn hình yêu cầu rồi nhập thông tin vận chuyển.")]
    [InlineData("Nội dung tham khảo: chở 10 bao gạo đến Thủ Đức.")]
    public void GroundingPreservesOrdinaryAnswersAndReads(string answer) =>
        Assert.Equal(answer, AiProposalSpeech.Ground(answer, false, false, false));

    [Theory]
    [InlineData("Tôi đã chuẩn bị bản nháp yêu cầu vận chuyển.")]
    [InlineData("Bạn hãy kiểm tra thông tin trên thẻ và xác nhận nhé.")]
    [InlineData("Đề xuất vừa được chuẩn bị, bạn xem giúp tôi.")]
    [InlineData("Bạn cần điều chỉnh bản nháp yêu cầu vận chuyển vừa rồi không?")]
    [InlineData("Đề xuất đã được tạo. Bạn xác nhận để tiếp tục nhé.")]
    [InlineData("Yêu cầu vận chuyển đã được chuẩn bị, bạn xác nhận để tiếp tục.")]
    [InlineData("Mình đã chuẩn bị yêu cầu vận chuyển cho Tuấn Tess. Bạn xác nhận nhé.")]
    [InlineData("Đã tạo thành công yêu cầu REQ-000099.")]
    [InlineData("**Đề xuất** đã được\n**tạo**.\nBạn xác nhận để tiếp tục nhé.")]
    public void GroundingSuppressesUnsupportedDraftAndCardReferences(string answer) =>
        Assert.Equal(AiProposalSpeech.NoPreview, AiProposalSpeech.Ground(answer, false, false, false));

    [Fact]
    public void GroundingKeepsUsefulTextAroundUnsupportedClaim()
    {
        var answer = "Gạo gồm 10 bao, tổng 1.500 kg. Đề xuất đã được tạo. Bạn xác nhận nhé. Cần thêm số điện thoại điểm lấy.";
        var grounded = AiProposalSpeech.Ground(answer, false, false, true);
        Assert.Equal("Gạo gồm 10 bao, tổng 1.500 kg. Cần thêm số điện thoại điểm lấy.\n\n" + AiProposalSpeech.NoPreview, grounded);
    }

    private static JsonElement Json(string value) => JsonSerializer.Deserialize<JsonElement>(value);
}

public sealed class AiPreviewSchemaTests
{
    [Theory]
    [InlineData("{\"startAt\":null}")]
    [InlineData("{\"desiredDeliveryAt\":null}")]
    [InlineData("{\"startAt\":123}")]
    [InlineData("{\"startAt\":\"mai 8 giờ\"}")]
    [InlineData("{\"startAt\":\"2026-12-25T08:00:00\"}")]
    [InlineData("{\"startAt\":\"2026-02-30T08:00:00+07:00\"}")]
    [InlineData("{\"desiredDeliveryAt\":\"2026-12-25T25:00:00+07:00\"}")]
    [InlineData("{\"requestId\":41}")]
    [InlineData("{\"actorId\":1}")]
    [InlineData("{\"payload\":{}}")]
    public async Task ActualMcpRejectsMalformedAmbiguousNullOrUndeclaredOverridesBeforeHandler(string json)
    {
        var called = 0;
        await using var session = await new LogisticsMcpSessionFactory().OpenAsync(_ => Task.CompletedTask,
            (_, _, _) => { called++; return Task.FromResult(AiJson.Element(new { unexpected = true })); }, CancellationToken.None);
        var response = await session.CallAsync("preview_transport_plan", JsonDocument.Parse(json).RootElement, CancellationToken.None);
        Assert.Equal("InvalidArguments", response.GetProperty("error").GetString()); Assert.Equal(0, called);
    }
    [Theory]
    [InlineData("{}", false)]
    [InlineData("""{"scenarioId":"1ee99758-216c-4611-b55a-aab5e1f1928d","startAt":"2026-12-25T08:00:00+07:00"}""", true)]
    [InlineData("""{"scenarioId":"1ee99758-216c-4611-b55a-aab5e1f1928d","desiredDeliveryAt":"2026-12-25T02:00:00Z","checkDrivers":true}""", true)]
    [InlineData("""{"scenarioId":"1ee99758-216c-4611-b55a-aab5e1f1928d","checkDrivers":true}""", false)]
    [InlineData("{\"startAt\":\"2026-12-25T08:00:00+07:00\"}", true)]
    [InlineData("{\"desiredDeliveryAt\":\"2026-12-25T02:00:00Z\"}", true)]
    public async Task ActualMcpPreservesOmissionAndAcceptsExplicitOffsetDates(string json, bool overridden)
    {
        await using var session = await new LogisticsMcpSessionFactory().OpenAsync(_ => Task.CompletedTask,
            (_, args, _) => Task.FromResult(AiJson.Element(new { overridden = AiToolCatalog.ReadPreview(args).HasOverrides })), CancellationToken.None);
        var tools = await session.ListAsync(CancellationToken.None);
        var preview = tools.Single(t => t.Name == "preview_transport_plan");
        Assert.Equal(new[] { "areaOnly", "checkDrivers", "desiredDeliveryAt", "requestCode", "scenarioId", "startAt", "suggestOrder", "useOriginal" },
            preview.Schema.GetProperty("properties").EnumerateObject().Select(p => p.Name).OrderBy(name => name));
        var response = await session.CallAsync("preview_transport_plan", JsonDocument.Parse(json).RootElement, CancellationToken.None);
        Assert.Equal(overridden, response.GetProperty("overridden").GetBoolean());
    }

    [Theory]
    [InlineData("""{"suggestOrder":true,"useOriginal":true}""", "$.scenarioId")]
    [InlineData("""{"checkDrivers":true,"useOriginal":true}""", "$.scenarioId")]
    [InlineData("""{"areaOnly":true}""", "$.areaOnly")]
    [InlineData("""{}""", "$.scenarioId")]
    public async Task ActualMcpExplainsConflictingOrIncompleteScenarioOptions(string options, string path)
    {
        var args = System.Text.Json.Nodes.JsonNode.Parse(options)!.AsObject();
        args["scenarioId"] = Guid.NewGuid();
        await using var session = await new LogisticsMcpSessionFactory().OpenAsync(_ => Task.CompletedTask,
            (_, _, _) => throw new InvalidOperationException("Invalid combinations must not reach the handler."), CancellationToken.None);
        var response = await session.CallAsync("preview_transport_plan", AiJson.Element(args), CancellationToken.None);
        Assert.Equal("InvalidArguments", response.GetProperty("error").GetString());
        var issue = response.GetProperty("argumentIssue");
        Assert.Equal(path, issue.GetProperty("path").GetString());
        Assert.NotEmpty(issue.GetProperty("expected").GetString()!);
    }
}

public sealed class AiTextPartTests
{
    public static TheoryData<string[],string> Messages=>new()
    {
        { ["Chào bạn",", có cần chọn bốc/dỡ theo từng điểm."],"Chào bạn, có cần chọn bốc/dỡ theo từng điểm." },
        { ["4. **Thời"," gian mong muốn:** Ngày giờ lấy và giao."],"4. **Thời gian mong muốn:** Ngày giờ lấy và giao." },
        { ["Giờ"," ","mong muốn",": ","08:00"],"Giờ mong muốn: 08:00" },
        { ["Chào bạn","\n\n","1. **Thông tin:** Ngày giờ","\n","2. **Liên hệ:** Người nhận"],"Chào bạn\n\n1. **Thông tin:** Ngày giờ\n2. **Liên hệ:** Người nhận" }
    };
    [Theory][MemberData(nameof(Messages))]
    public async Task TextPartsJoinVerbatimWithoutInventingLineBreaks(string[] fragments,string expected)
    {
        var parts=new JsonArray(new JsonObject{["thought"]=true,["text"]="PRIVATE_REASONING"});
        foreach(var text in fragments)parts.Add(new JsonObject{["text"]=text});
        parts.Add(new JsonObject{["thoughtSignature"]="PRIVATE_SIGNATURE"});
        var model=new McpProtocolTests.ScriptModel((_,_)=>new JsonObject{["role"]="model",["parts"]=parts.DeepClone()});
        await using var mcp=await new LogisticsMcpSessionFactory().OpenAsync(_=>Task.CompletedTask,
            (_,_,_)=>Task.FromResult(AiJson.Element(new{})),default);
        var result=await new AiChatOrchestrator(model).RunAsync("fixture",new JsonArray(),mcp,new(),default);
        Assert.Equal(expected,result.Answer);Assert.DoesNotContain("PRIVATE",result.Answer);Assert.Equal(1,model.Calls);
    }
}
