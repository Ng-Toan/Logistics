using Logistics.Application.AiAssistant;
using Logistics.Contracts.AiAssistant;
using Logistics.Infrastructure.AiAssistant.Gemini;
using Microsoft.Extensions.Options;
using System.Net.Http.Headers;
using System.Net;
using System.Text.Json.Nodes;
using System.Text.Json;

namespace Logistics.UnitTests.AiAssistant;

public sealed partial class GeminiAdapterTests
{
    private static GeminiModel Model(HttpMessageHandler handler, bool enabled = true) => new(new HttpClient(handler),
        Options.Create(new AiAssistantOptions { Enabled = enabled, ApiKey = "test-placeholder-not-real" }));
    [Fact]
    public async Task GenerationUsesConfiguredModelHeaderAndReportsOnlyRealUsage()
    {
        var handler = new Handler(async (request, _) =>
        {
            Assert.Equal("generativelanguage.googleapis.com", request.RequestUri!.Host);
            Assert.Contains("gemini-3.5-flash-lite:generateContent", request.RequestUri.AbsolutePath);
            Assert.Equal("", request.RequestUri.Query);
            Assert.Equal("test-placeholder-not-real", Assert.Single(request.Headers.GetValues("x-goog-api-key")));
            var json = JsonDocument.Parse(await request.Content!.ReadAsStringAsync());
            Assert.Equal("fixture system", json.RootElement.GetProperty("systemInstruction").GetProperty("parts")[0].GetProperty("text").GetString());
            return Ok("""{"candidates":[{"finishReason":"STOP","content":{"role":"model","parts":[{"text":"Xin chào"}]}}],"usageMetadata":{"promptTokenCount":123,"candidatesTokenCount":17}}""");
        });
        var result = await Model(handler).GenerateAsync("fixture system", new JsonArray(), [], CancellationToken.None);
        Assert.Equal(123, result.InputTokens); Assert.Equal(17, result.OutputTokens);
    }
    [Fact]
    public async Task QuotaRetriesOnceHonorsRetryAfterAndMissingUsageStaysNull()
    {
        var handler = new Handler((_, count) =>
        {
            if (count == 1)
            {
                var quota = new HttpResponseMessage(HttpStatusCode.TooManyRequests);
                quota.Headers.RetryAfter = new RetryConditionHeaderValue(TimeSpan.Zero); return Task.FromResult(quota);
            }
            return Task.FromResult(Ok("""{"candidates":[{"content":{"role":"model","parts":[{"text":"Tiếp tục"}]}}]}"""));
        });
        var reply = await Model(handler).GenerateAsync("fixture", new JsonArray(), [], CancellationToken.None);
        Assert.Equal(2, handler.Calls); Assert.Null(reply.InputTokens); Assert.Null(reply.OutputTokens);
    }
    [Fact]
    public async Task LongRetryAfterStopsWithoutWaitingOrReadingProviderErrorBody()
    {
        var handler = new Handler((_, _) =>
        {
            var quota = new HttpResponseMessage(HttpStatusCode.TooManyRequests) { Content = new StringContent("never expose this") };
            quota.Headers.RetryAfter = new RetryConditionHeaderValue(TimeSpan.FromMinutes(1)); return Task.FromResult(quota);
        });
        var error = await Assert.ThrowsAsync<AiAssistantException>(() => Model(handler).GenerateAsync("fixture", new JsonArray(), [], CancellationToken.None));
        Assert.Equal("ProviderRateLimited", error.Code); Assert.Equal(1, handler.Calls); Assert.DoesNotContain("never expose", error.ToString());
    }
    [Theory]
    [InlineData("{}")]
    [InlineData("{\"candidates\":[]}")]
    [InlineData("{\"candidates\":[{\"finishReason\":\"MAX_TOKENS\"}]}")]
    public async Task EmptyOrTruncatedResponsesFailExplicitly(string body)
    {
        await Assert.ThrowsAsync<AiAssistantException>(() => Model(new Handler((_, _) => Task.FromResult(Ok(body))))
            .GenerateAsync("fixture", new JsonArray(), [], CancellationToken.None));
    }
    [Theory]
    [InlineData("MAX_TOKENS", "OutputTruncated")]
    [InlineData("MALFORMED_FUNCTION_CALL", "ProviderToolCallStopped")]
    [InlineData("UNEXPECTED_TOOL_CALL", "ProviderToolCallStopped")]
    [InlineData("MISSING_THOUGHT_SIGNATURE", "ProviderToolCallStopped")]
    [InlineData("SAFETY", "CandidateFiltered")]
    [InlineData("SPII", "CandidateFiltered")]
    [InlineData("RECITATION", "CandidateFiltered")]
    [InlineData("OTHER", "ProviderStopped")]
    [InlineData("MALFORMED_RESPONSE", "ProviderStopped")]
    [InlineData("CONTINUATION", "OutputTruncated")]
    [InlineData("CANARY_UNKNOWN_FINISH", "ProviderStopped")]
    public async Task RejectedCandidateKeepsOnlySafeMetadataAndNeverFallsBackToAnotherCandidate(string reason, string category)
    {
        var payload = $$$"""
            {"candidates":[{"index":0,"finishReason":"{{{reason}}}","finishMessage":"CANARY_FINISH_MESSAGE",
                            "content":{"parts":[{"text":"CANARY_PART"}]}},
                           {"index":1,"finishReason":"STOP","content":{"parts":[{"text":"CANARY_OTHER_CANDIDATE"}]}}],
             "usageMetadata":{"promptTokenCount":499,"candidatesTokenCount":20,"totalTokenCount":599,"thoughtsTokenCount":80,"cachedContentTokenCount":35}}
            """;
        var handler = new Handler(async (request, attemptNumber) =>
        {
            Assert.Equal(1, attemptNumber);
            using var requestJson = JsonDocument.Parse(await request.Content!.ReadAsStringAsync());
            var config = requestJson.RootElement.GetProperty("generationConfig");
            Assert.Equal(4096, config.GetProperty("maxOutputTokens").GetInt32());
            Assert.False(config.TryGetProperty("thinkingConfig", out _));
            return Ok(payload);
        });
        var (observation, records) = Observe();
        var exception = await Assert.ThrowsAsync<AiAssistantException>(() => Model(handler)
            .GenerateObservedAsync("fixture", [], [], observation, CancellationToken.None));
        Assert.Equal("IncompleteModelOutput", exception.Code);
        Assert.Equal(200, exception.HttpStatus);
        Assert.Equal(1, handler.Calls);
        var attempt = Assert.Single(records, a => a.Kind == "Http");
        Assert.Equal(observation.TurnId, attempt.TurnId);
        Assert.Equal(observation.CallId, attempt.CallId);
        Assert.Equal(observation.Ordinal, attempt.CallOrdinal);
        Assert.Equal(1, attempt.AttemptOrdinal);
        Assert.Equal(records.Single(a => a.Kind == "HttpStart").AttemptId, attempt.AttemptId);
        Assert.Equal(System.Text.Encoding.UTF8.GetByteCount(payload), attempt.OutputBytes);
        Assert.Equal((499, 20, 599, 80, 35), (attempt.InputTokens, attempt.OutputTokens, attempt.TotalTokens, attempt.ThoughtTokens, attempt.CachedTokens));
        var diagnostic = Assert.IsType<Logistics.Contracts.AiAssistant.AiProviderResponseDetails>(attempt.ProviderResponse);
        Assert.Equal(category, diagnostic.Category);
        Assert.Equal(reason.StartsWith("CANARY") ? "UNKNOWN" : reason, diagnostic.FinishReason);
        Assert.True(diagnostic.HasFinishMessage);
        Assert.Equal((2, 0, 1, 0), (diagnostic.CandidateCount, diagnostic.CandidateIndex, diagnostic.PartCount, diagnostic.FunctionCallCount));
        Assert.DoesNotContain("CANARY", JsonSerializer.Serialize(records));
    }

    [Theory]
    [InlineData("{}", "NoCandidate")]
    [InlineData("{\"candidates\":[]}", "NoCandidate")]
    [InlineData("{\"promptFeedback\":{\"blockReason\":\"SAFETY\",\"blockReasonMessage\":\"CANARY_PROMPT\"}}", "PromptBlocked")]
    [InlineData("{\"candidates\":[{\"finishReason\":\"STOP\"}]}", "MissingContent")]
    [InlineData("{\"candidates\":[{\"content\":{\"parts\":[]}}]}", "MissingParts")]
    [InlineData("{\"candidates\":[{\"content\":{\"parts\":[{\"functionCall\":{\"args\":{}}}]}}]}", "InvalidFunctionCall")]
    [InlineData("{\"candidates\":[", "InvalidJson")]
    [InlineData("{\"candidates\":{}}", "InvalidEnvelope")]
    public async Task FailureWithNoUsableContentHasDistinctMetadata(string payload, string category)
    {
        var handler = new Handler((_, _) => Task.FromResult(Ok(payload)));
        var (observation, records) = Observe();
        var exception = await Assert.ThrowsAsync<AiAssistantException>(() => Model(handler)
            .GenerateObservedAsync("fixture", [], [], observation, CancellationToken.None));
        Assert.Equal("InvalidModelOutput", exception.Code);
        var attempt = Assert.Single(records, a => a.Kind == "Http");
        Assert.Equal(200, attempt.HttpStatus);
        Assert.Null(attempt.InputTokens);
        Assert.Null(attempt.OutputTokens);
        Assert.Equal(category, attempt.ProviderResponse?.Category);
        Assert.Equal(category == "PromptBlocked" ? "SAFETY" : null, attempt.ProviderResponse?.PromptBlockReason);
        Assert.DoesNotContain("CANARY", JsonSerializer.Serialize(records));
    }

    private static (AiModelObservation Observation, List<AiInvocation> Records) Observe()
    {
        var records = new List<AiInvocation>();
        return (new(Guid.NewGuid(), Guid.NewGuid(), 3, attempt =>
        {
            records.Add(attempt);
            return Task.CompletedTask;
        }), records);
    }

    [Fact]
    public async Task DisabledAssistantMakesNoNetworkCalls()
    {
        var handler = new Handler((_, _) => throw new InvalidOperationException("No network allowed"));
        await Assert.ThrowsAsync<AiAssistantException>(() => Model(handler, false).GenerateAsync("fixture", new JsonArray(), [], CancellationToken.None));
        Assert.Equal(0, handler.Calls);
    }
    private static HttpResponseMessage Ok(string json) => new(HttpStatusCode.OK) { Content = new StringContent(json, System.Text.Encoding.UTF8, "application/json") };
    private sealed class Handler(Func<HttpRequestMessage, int, Task<HttpResponseMessage>> send) : HttpMessageHandler
    {
        public int Calls { get; private set; }
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) => send(request, ++Calls);
    }
}

public sealed partial class GeminiAdapterTests
{
    [Fact]
    public async Task MalformedDiagnosisKeepsShapeAndDeclaredToolHintButNeverSensitiveText()
    {
        const string response = """
            {"candidates":[{"finishReason":"MALFORMED_FUNCTION_CALL","finishMessage":"Bad call default_api.search_customers(CANARY_PRIVATE_ARGUMENT)",
              "content":{"parts":[{"thought":true,"text":"CANARY_PRIVATE_THOUGHT","thoughtSignature":"CANARY_SIGNATURE"}]}}]}
            """;
        var contents = JsonNode.Parse("""
            [{"role":"user","parts":[{"text":"CANARY_USER_ADDRESS_PHONE"}]},
             {"role":"model","parts":[{"functionCall":{"name":"search_customers","args":{"query":"CANARY_CUSTOMER"}},"thoughtSignature":"CANARY_OLD_SIGNATURE"}]},
             {"role":"user","parts":[{"functionResponse":{"name":"search_customers","response":{"data":"CANARY_CONTACT"}}}]}]
            """)!.AsArray();
        var snapshot = contents.ToJsonString();
        var tools = new[] { new AiToolDefinition("search_customers", "server description", JsonSerializer.SerializeToElement(new { type = "object" })) };
        var (observation, records) = Observe();
        observation = observation with { Stage = "Correction", Context = new(false, false, false, false) };
        await Assert.ThrowsAsync<AiAssistantException>(() => Model(new Handler((_, _) => Task.FromResult(Ok(response))))
            .GenerateObservedAsync("CANARY_SYSTEM_PROMPT", contents, tools, observation, default));
        var diagnostic = Assert.Single(records, i => i.Kind == "Http").ProviderResponse!;
        var request = Assert.IsType<AiProviderRequestDetails>(diagnostic.Request);
        Assert.Equal("gemini-diag-v1", request.Version); Assert.Equal("Correction", request.Stage);
        Assert.Equal("search_customers", diagnostic.FinishMessageToolHint);
        Assert.Equal((3, 1, 1, 0, 0, 1), (request.MessageCount, request.FunctionCalls, request.FunctionResponses,
            request.ResponsesWithoutCall, request.CallsWithoutResponse, request.SignedParts));
        Assert.False(request.Context!.SelectedCustomer); Assert.Equal(64, request.SchemaFingerprint.Length);
        Assert.DoesNotContain("CANARY", JsonSerializer.Serialize(records)); Assert.Equal(snapshot, contents.ToJsonString());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SchemaFingerprintDistinguishesJsonRecoveryFromFunctionCalling(bool structured)
    {
        var handler = new Handler((_, _) => Task.FromResult(Ok("""{"candidates":[{"finishReason":"STOP","content":{"parts":[{"text":"ok"}]}}]}""")));
        var (observation, records) = Observe();
        var tools = new[] { new AiToolDefinition("search_customers", "fixture", JsonSerializer.SerializeToElement(new { type = "object" })) };
        await Model(handler).GenerateObservedAsync("fixture", [], tools, observation, default);
        var first = records.Last(i => i.Kind == "Http").ProviderResponse!.Request!;
        if (structured) observation = observation with { ResponseJsonSchema = tools[0].Schema, Stage = "StructuredDraftRecovery" };
        await Model(handler).GenerateObservedAsync("different instruction", [], structured ? [] : tools, observation, default);
        var second = records.Last(i => i.Kind == "Http").ProviderResponse!.Request!;
        Assert.Equal(!structured, first.SchemaFingerprint == second.SchemaFingerprint);
        Assert.Equal(first.RuntimeBuild, second.RuntimeBuild);
    }
}
