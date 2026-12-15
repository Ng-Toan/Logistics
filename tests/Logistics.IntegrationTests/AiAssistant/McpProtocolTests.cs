using System.Text.Json;
using System.Text.Json.Nodes;
using Logistics.Application.AiAssistant;
using Logistics.Infrastructure.AiAssistant;
using Logistics.Infrastructure.AiAssistant.Mcp;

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
