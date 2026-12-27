using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using Logistics.Application.AiAssistant;
using Logistics.Contracts.AiAssistant;
using Logistics.Infrastructure.AiAssistant.Gemini;
using Logistics.Infrastructure.AiAssistant.Mcp;
using Logistics.Infrastructure.AiAssistant;
using Microsoft.Extensions.Options;

namespace Logistics.UnitTests.AiAssistant;

public sealed class AiToolRecoveryTests
{
    private static readonly AiToolContext EmptyContext = new(false, false, false, false);

    [Theory]
    [InlineData("Vui lòng chọn địa điểm chính xác cho điểm lấy hàng (Bệnh viện Thủ Đức) và điểm giao hàng (Vincom Thủ Đức) trên bản đồ để tiếp tục chuẩn bị bản xem trước yêu cầu vận chuyển.")]
    [InlineData("Bạn chọn điểm lấy và điểm giao trên bản đồ để tiếp tục nhé.")]
    [InlineData("Mở bản đồ và xác nhận vị trí giúp mình.")]
    [InlineData("Bạn bấm nút chọn vị trí cho điểm lấy.")]
    [InlineData("Bạn có thể chọn điểm lấy và giao trên bản đồ để tiếp tục.")]
    [InlineData("Chưa có thẻ, vui lòng chọn địa điểm trên bản đồ.")]
    [InlineData("Bạn cần chọn địa điểm lấy và giao trên bản đồ để tiếp tục.")]
    [InlineData("Bạn nên chọn địa điểm trên bản đồ để tiếp tục.")]
    [InlineData("Để tiếp tục, bạn cần phải chọn địa điểm trên bản đồ.")]
    public void LocationInstructionsAreNotPublishedWithoutBackendCards(string answer)
    {
        Assert.Equal(AiProposalSpeech.NoPreview, AiProposalSpeech.Ground(answer, false, false, false));
    }

    [Theory]
    [InlineData("Bạn cho mình địa chỉ chính xác của điểm lấy nhé.")]
    [InlineData("Chưa tạo được yêu cầu. Bạn xác nhận địa chỉ lấy giúp mình nhé.")]
    [InlineData("Nếu có thẻ bản đồ, bạn chọn địa điểm trên bản đồ.")]
    [InlineData("Ví dụ: ‘chọn vị trí’ là bước kiểm tra địa chỉ.")]
    [InlineData("Bạn đã nói “Vui lòng chọn địa điểm trên bản đồ”. Bạn muốn hỏi về địa chỉ nào?")]
    public void OrdinaryAddressQuestionsAndHypotheticalGuidanceRemainUnchanged(string answer)
    {
        Assert.Equal(answer, AiProposalSpeech.Ground(answer, false, false, false));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    public async Task LookupAndGeocodesBeforeMalformedCanRecoverWithoutInventingAnInterface(int responseKind)
    {
        var lookupOnly = responseKind != 0;
        var mapClaim = responseKind == 2;
        var payload = new JsonObject
        {
            ["customerId"] = 17, ["stops"] = new JsonArray(
                new JsonObject { ["clientKey"] = "lay_1", ["address"] = "Điểm lấy fixture" },
                new JsonObject { ["clientKey"] = "giao_1", ["address"] = "Điểm giao fixture" })
        };
        using var provider = new Provider((round, _) => round switch
        {
            1 => Reply(Call("search_customers", new() { ["query"] = "Tuấn Tess", ["purpose"] = "Lookup" })),
            2 => Reply(Call("geocode_address", new() { ["address"] = "Điểm lấy fixture" }),
                Call("geocode_address", new() { ["address"] = "Điểm giao fixture" })),
            3 => Malformed(),
            _ => Reply(Text(lookupOnly ? new JsonObject { ["answer"] = mapClaim
                ? "Bạn cần chọn địa điểm lấy và giao trên bản đồ để tiếp tục." : "Đây là kết quả tra cứu hai địa chỉ." }.ToJsonString() :
                new JsonObject { ["payload"] = payload.DeepClone() }.ToJsonString()))
        });
        await using var session = new Session(17);
        var result = await Run(provider, session, EmptyContext);

        Assert.Equal(4, provider.Bodies.Count);
        var recovery = provider.Bodies[3];
        Assert.Null(recovery["tools"]);
        var schema = recovery["generationConfig"]!["responseJsonSchema"]!;
        Assert.NotNull(schema["properties"]!["answer"]);
        Assert.Equal(17, schema["properties"]!["payload"]!["properties"]!["customerId"]!["enum"]![0]!.GetValue<int>());
        Assert.Equal(2, session.Calls.Count(c => c.Name == "geocode_address"));
        Assert.Equal(lookupOnly ? mapClaim ? "AwaitingInformation" : "Completed" : "AwaitingCustomer", result.State);
        Assert.Equal(lookupOnly ? 0 : 1, session.Calls.Count(c => c.Name == "prepare_request_draft"));
        if (lookupOnly) Assert.Equal(mapClaim ? AiProposalSpeech.NoPreview : "Đây là kết quả tra cứu hai địa chỉ.", result.Answer);
    }

    [Fact]
    public async Task UnavailableMapInstructionAfterLightweightRepairDoesNotCompleteSuccessfully()
    {
        const string invalid = "Vui lòng chọn địa điểm lấy và giao trên bản đồ để tiếp tục.";
        using var provider = new Provider((round, _) => round == 1 ? Malformed() : Reply(Text(invalid)));
        await using var session = new Session();
        var result = await new AiChatOrchestrator(provider.Model).RunAsync("fixture", [], session, new(), default,
            groundAnswer: (answer, _) => Task.FromResult(AiProposalSpeech.Ground(answer, false, false, false)), toolContext: EmptyContext);

        Assert.Equal(AiProposalSpeech.NoPreview, result.Answer);
        Assert.Equal("UnverifiedProposalReply", result.StopReason);
        Assert.NotEqual("Completed", result.State);
        Assert.Equal(2, provider.Bodies.Count);
        Assert.Empty(session.Calls);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(2)]
    public async Task AmbiguousOrEmptyLookupDoesNotEnableLocalDraftRecovery(int matches)
    {
        using var provider = new Provider((round, _) => round switch
        {
            1 => Reply(Call("search_customers", new() { ["query"] = "Tuấn", ["purpose"] = "Lookup" })),
            2 => Reply(Call("geocode_address", new() { ["address"] = "Điểm lấy fixture" })),
            3 => Malformed(),
            _ => Reply(Text("Bạn cho mình mã khách cụ thể nhé."))
        });
        await using var session = new Session(17, matches);
        var result = await Run(provider, session, EmptyContext);

        Assert.Equal(6, ToolNames(provider.Bodies[3]).Length);
        Assert.Null(provider.Bodies[3]["generationConfig"]!["responseJsonSchema"]);
        Assert.DoesNotContain(session.Calls, call => call.Name == "prepare_request_draft");
        Assert.Equal("Bạn cho mình mã khách cụ thể nhé.", result.Answer);
    }

    [Theory]
    [InlineData("{}")]
    [InlineData("{\"customerId\":18}")]
    public async Task StructuredLookupRecoveryRejectsMissingOrDifferentCustomerInsteadOfChoosingOne(string payload)
    {
        using var provider = new Provider((round, _) => round switch
        {
            1 => Reply(Call("search_customers", new() { ["query"] = "Tuấn", ["purpose"] = "Lookup" })),
            2 => Reply(Call("geocode_address", new() { ["address"] = "Điểm lấy fixture" })),
            3 => Malformed(),
            _ => Reply(Text(new JsonObject { ["payload"] = JsonNode.Parse(payload) }.ToJsonString()))
        });
        await using var session = new Session(17);
        var error = await Assert.ThrowsAsync<AiAssistantException>(() => Run(provider, session, EmptyContext));

        Assert.Equal("InvalidModelOutput", error.Code);
        Assert.Equal(4, provider.Bodies.Count);
        Assert.DoesNotContain(session.Calls, call => call.Name == "prepare_request_draft");
    }

    [Fact]
    public async Task FailedGeocodeDoesNotEnableLocalDraftRecovery()
    {
        using var provider = new Provider((round, _) => round switch
        {
            1 => Reply(Call("search_customers", new() { ["query"] = "Tuấn", ["purpose"] = "Lookup" })),
            2 => Reply(Call("geocode_address", new() { ["address"] = "Điểm lấy fixture" })),
            3 => Malformed(),
            _ => Reply(Text("Chưa có kết quả địa chỉ để tiếp tục."))
        });
        await using var session = new Session(17, geocodeFails: true);
        await Run(provider, session, EmptyContext);

        Assert.Equal(6, ToolNames(provider.Bodies[3]).Length);
        Assert.Null(provider.Bodies[3]["generationConfig"]!["responseJsonSchema"]);
        Assert.DoesNotContain(session.Calls, call => call.Name == "prepare_request_draft");
    }

    [Theory]
    [InlineData(false, false, false)]
    [InlineData(true, true, false)]
    [InlineData(false, true, false)]
    [InlineData(false, true, true)]
    [InlineData(false, false, true)]
    public async Task ProviderOnlyReceivesToolsWhoseProposalPrerequisitesExist(bool prepared, bool hasProposal, bool existingRequest)
    {
        using var provider = new Provider((_, _) => Reply(Text("Bạn muốn xem thông tin nào?")));
        await using var session = new Session();
        await Run(provider, session, new(true, prepared, hasProposal, existingRequest));

        var names = ToolNames(Assert.Single(provider.Bodies));
        Assert.Equal(prepared && !existingRequest, names.Contains("update_proposal_contacts"));
        Assert.Equal(prepared && !existingRequest, names.Contains("create_request_draft"));
        Assert.Equal(hasProposal, names.Contains("present_request_result"));
        Assert.Equal(!existingRequest && (!hasProposal || prepared), names.Contains("prepare_request_draft"));
        Assert.Contains("validate_request_proposal", names);
        Assert.Contains("analyze_transport", names);
        Assert.Contains("search_customers", names);
        Assert.Empty(session.Calls);
    }

    [Theory]
    [InlineData("Soạn yêu cầu cho khách Tuấn Tess, 10 bao gạo 1000 kg.")]
    [InlineData("1. Khách Tuấn Tess. 2. Lấy tại bệnh viện, giao tới trung tâm thương mại. 3. Gạo 1000 kg.")]
    public async Task MalformedInitialCallCanRecoverCustomerChoiceWithoutLosingUserData(string message)
    {
        var originalSchemas = JsonSerializer.Serialize(AiToolCatalog.Definitions);
        using var provider = new Provider((round, _) => round == 1 ? Malformed() :
            Reply(Call("search_customers", new() { ["query"] = "Tuấn Tess", ["purpose"] = "SelectForDraft" })));
        await using var session = new Session();
        var result = await Run(provider, session, EmptyContext, message);

        Assert.Equal("AwaitingCustomer", result.State);
        Assert.Equal("search_customers", Assert.Single(session.Calls).Name);
        Assert.Equal(2, provider.Bodies.Count);
        var initialTools = ToolNames(provider.Bodies[0]);
        var recoveryTools = ToolNames(provider.Bodies[1]);
        Assert.Contains("prepare_request_draft", initialTools);
        Assert.Contains("validate_request_proposal", initialTools);
        Assert.Equal(6, recoveryTools.Length);
        Assert.DoesNotContain("prepare_request_draft", recoveryTools);
        Assert.DoesNotContain("validate_request_proposal", recoveryTools);
        Assert.Equal(provider.Bodies[0]["contents"]!.ToJsonString(), provider.Bodies[1]["contents"]!.ToJsonString());
        Assert.Equal(message, provider.Bodies[1]["contents"]![0]!["parts"]![0]!["text"]!.GetValue<string>());
        var requests = result.Invocations.Where(i => i.Kind == "Http").Select(i => i.ProviderResponse!.Request!).ToArray();
        Assert.Equal("Initial", requests[0].Stage);
        Assert.Equal("Correction", requests[1].Stage);
        Assert.NotEqual(requests[0].SchemaFingerprint, requests[1].SchemaFingerprint);
        Assert.Equal(originalSchemas, JsonSerializer.Serialize(AiToolCatalog.Definitions));
    }

    [Theory]
    [InlineData("Lookup")]
    [InlineData("ClarifyLookup")]
    public async Task MalformedLookupKeepsItsPurposeAndRestoresToolsAfterThePairedResponse(string purpose)
    {
        using var provider = new Provider((round, _) => round switch
        {
            1 => Malformed(),
            2 => Reply(Call("search_customers", new() { ["query"] = "Tuấn Tess", ["purpose"] = purpose })),
            _ => Reply(Text("Đây là kết quả tra cứu khách hàng."))
        });
        await using var session = new Session();
        var result = await Run(provider, session, EmptyContext, "Chỉ tra cứu thông tin khách Tuấn Tess.");

        Assert.Equal("Completed", result.State);
        Assert.Equal(purpose, Assert.Single(session.Calls).Arguments.GetProperty("purpose").GetString());
        Assert.Equal(3, provider.Bodies.Count);
        Assert.Equal(ToolNames(provider.Bodies[0]), ToolNames(provider.Bodies[2]));
        var parts = provider.Bodies[2]["contents"]![2]!["parts"]!.AsArray();
        Assert.Equal("search_customers", Assert.Single(parts)!["functionResponse"]!["name"]!.GetValue<string>());
        var recoveryPrompt = provider.Bodies[1]["systemInstruction"]!["parts"]![0]!["text"]!.GetValue<string>();
        Assert.Contains("Lookup hoặc ClarifyLookup", recoveryPrompt);
        Assert.DoesNotContain("Trong lượt sửa này dùng nhóm công cụ nhẹ", provider.Bodies[2]["systemInstruction"]!.ToJsonString());
    }

    [Theory]
    [InlineData("analyze_transport")]
    [InlineData("preview_transport_plan")]
    [InlineData("preview_handling_price")]
    public async Task MalformedGeneralConversationCanStillAnalyzeAnExplicitRequest(string tool)
    {
        var args = new JsonObject { ["requestCode"] = "REQ-000001" };
        if (tool != "preview_transport_plan") args["source"] = "Request";
        if (tool == "analyze_transport") args["action"] = "Calculate";
        using var provider = new Provider((round, _) => round switch
        {
            1 => Malformed(),
            2 => Reply(Call(tool, args)),
            _ => Reply(Text("Đã nhận kết quả từ backend."))
        });
        await using var session = new Session();
        var result = await Run(provider, session, EmptyContext, "Tính phương án cho REQ-000001.");

        Assert.Equal("Completed", result.State);
        var executed = Assert.Single(session.Calls);
        Assert.Equal(tool, executed.Name);
        Assert.Equal("REQ-000001", executed.Arguments.GetProperty("requestCode").GetString());
        Assert.DoesNotContain(session.Calls, c => c.Name == "search_customers");
    }

    [Fact]
    public async Task ToolOmittedFromRecoveryCannotExecuteEvenIfItWasAvailableInitially()
    {
        using var provider = new Provider((round, _) => round switch
        {
            1 => Malformed(),
            2 => Reply(Call("prepare_request_draft", new() { ["payload"] = new JsonObject() })),
            _ => Reply(Text("Bạn cho biết khách cần soạn yêu cầu nhé."))
        });
        await using var session = new Session();
        var result = await Run(provider, session, EmptyContext);

        Assert.Empty(session.Calls);
        Assert.Contains(result.Invocations, i => i.Kind == "Tool" && i.Name == "UnknownTool" && i.Code == "UnknownTool");
    }

    [Fact]
    public async Task ReadOnlyValidationRemainsAvailableWithoutPreparingOrSavingAProposal()
    {
        using var provider = new Provider((round, _) => round == 1 ?
            Reply(Call("validate_request_proposal", new() { ["payload"] = new JsonObject() })) : Reply(Text("Còn thiếu dữ kiện.")));
        await using var session = new Session();
        await Run(provider, session, EmptyContext, "Chỉ kiểm tra dữ liệu, chưa chuẩn bị đề xuất.");

        Assert.Equal("validate_request_proposal", Assert.Single(session.Calls).Name);
    }

    [Fact]
    public async Task CreatedProposalCanPresentItsReceiptWithoutPreparingAgain()
    {
        var args = new JsonObject
        {
            ["proposalId"] = Guid.NewGuid().ToString(), ["version"] = 2,
            ["fingerprint"] = new string('a', 64), ["cardId"] = Guid.NewGuid().ToString(), ["kind"] = "Receipt"
        };
        using var provider = new Provider((_, _) => Reply(Call("present_request_result", args)));
        await using var session = new Session();
        var result = await Run(provider, session, new(true, false, true, false), "Xem lại biên nhận đã tạo.");

        Assert.Equal("present_request_result", Assert.Single(session.Calls).Name);
        Assert.Equal("Receipt", result.StopReason);
        Assert.DoesNotContain("prepare_request_draft", ToolNames(Assert.Single(provider.Bodies)));
    }

    [Theory]
    [InlineData(1)]
    [InlineData(6)]
    public async Task RepeatedMalformedOutputUsesAtMostOneCorrection(int maxModelCalls)
    {
        using var provider = new Provider((_, _) => Malformed());
        await using var session = new Session();
        var error = await Assert.ThrowsAsync<AiAssistantException>(() =>
            Run(provider, session, EmptyContext, maxModelCalls: maxModelCalls));

        Assert.Equal("IncompleteModelOutput", error.Code);
        Assert.Equal(Math.Min(maxModelCalls, 2), provider.Bodies.Count);
        Assert.Empty(session.Calls);
    }

    [Fact]
    public async Task Provider503UsesHttpRetryWithoutStartingMalformedRecovery()
    {
        using var provider = new Provider((_, _) =>
        {
            var response = new HttpResponseMessage(HttpStatusCode.ServiceUnavailable);
            response.Headers.RetryAfter = new(System.TimeSpan.Zero);
            return response;
        });
        await using var session = new Session();
        var error = await Assert.ThrowsAsync<AiAssistantException>(() => Run(provider, session, EmptyContext));

        Assert.Equal("ProviderUnavailable", error.Code);
        Assert.Equal(2, provider.Bodies.Count);
        Assert.Equal(ToolNames(provider.Bodies[0]), ToolNames(provider.Bodies[1]));
        Assert.Empty(session.Calls);
    }

    private static Task<AiChatResult> Run(Provider provider, Session session, AiToolContext context,
        string message = "Soạn yêu cầu cho khách Tuấn Tess.", int maxModelCalls = 6) =>
        new AiChatOrchestrator(provider.Model).RunAsync("fixture", new JsonArray(new JsonObject
        {
            ["role"] = "user", ["parts"] = new JsonArray(new JsonObject { ["text"] = message })
        }), session, new() { MaxModelCalls = maxModelCalls }, default,
            groundAnswer: (answer, _) => Task.FromResult(AiProposalSpeech.Ground(answer, false, false, false)), toolContext: context);

    private static string[] ToolNames(JsonObject body) => body["tools"]![0]!["functionDeclarations"]!.AsArray()
        .Select(t => t!["name"]!.GetValue<string>()).ToArray();

    private static JsonObject Text(string text) => new() { ["text"] = text };

    private static JsonObject Call(string name, JsonObject arguments) => new()
    {
        ["functionCall"] = new JsonObject { ["name"] = name, ["args"] = arguments.DeepClone() }
    };

    private static HttpResponseMessage Reply(params JsonObject[] parts) => new(HttpStatusCode.OK)
    {
        Content = new StringContent(new JsonObject
        {
            ["candidates"] = new JsonArray(new JsonObject
            {
                ["finishReason"] = "STOP", ["content"] = new JsonObject
                {
                    ["role"] = "model", ["parts"] = new JsonArray(parts.Select(p => (JsonNode)p).ToArray())
                }
            })
        }.ToJsonString())
    };

    private static HttpResponseMessage Malformed() => new(HttpStatusCode.OK)
    {
        Content = new StringContent("""{"candidates":[{"finishReason":"MALFORMED_FUNCTION_CALL"}]}""")
    };

    private sealed class Provider(Func<int, JsonObject, HttpResponseMessage> reply) : HttpMessageHandler
    {
        private HttpClient? client;
        public List<JsonObject> Bodies { get; } = [];
        public GeminiModel Model => new(client ??= new HttpClient(this, false), Options.Create(new AiAssistantOptions
        {
            Enabled = true, ApiKey = "fixture-placeholder-never-sent-to-network"
        }));

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var body = JsonNode.Parse(await request.Content!.ReadAsStringAsync(ct))!.AsObject();
            Bodies.Add(body);
            return reply(Bodies.Count, body);
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing) client?.Dispose();
            base.Dispose(disposing);
        }
    }

    private sealed class Session(long? lookupCustomer = null, int lookupMatches = 1, bool geocodeFails = false) : IAiToolSession
    {
        public List<(string Name, JsonElement Arguments)> Calls { get; } = [];

        public Task<IReadOnlyList<AiToolDefinition>> ListAsync(CancellationToken ct) => Task.FromResult(AiToolCatalog.Definitions);

        public Task<JsonElement> CallAsync(string name, JsonElement arguments, CancellationToken ct)
        {
            AiToolCatalog.Check(name, arguments);
            Calls.Add((name, arguments.Clone()));
            object result = name switch
            {
                "search_customers" when arguments.GetProperty("purpose").GetString() == "SelectForDraft" =>
                    new { interaction = new { state = "AwaitingCustomer", purpose = "Draft" } },
                "search_customers" when lookupCustomer.HasValue => new
                {
                    hasMore = false, customers = Enumerable.Range(0, lookupMatches)
                        .Select(index => new { id = lookupCustomer.Value + index, eligible = true }).ToArray()
                },
                "prepare_request_draft" => new { interaction = new { state = "AwaitingCustomer", purpose = "Draft" } },
                "geocode_address" when geocodeFails => new { error = "GeocodeUnavailable" },
                "present_request_result" => new { draftAction = new AiVerifiedDraftAction("Receipt", Guid.NewGuid(), 2, new string('a', 64), Guid.NewGuid()) },
                _ => new { customers = Array.Empty<object>() }
            };
            return Task.FromResult(JsonSerializer.SerializeToElement(result, JsonSerializerOptions.Web));
        }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
