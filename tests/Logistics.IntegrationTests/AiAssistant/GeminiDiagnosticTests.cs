using System.Text.Json;
using System.Text.Json.Nodes;
using Logistics.Application.AiAssistant;
using Logistics.Contracts.AiAssistant;

namespace Logistics.IntegrationTests.AiAssistant;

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
