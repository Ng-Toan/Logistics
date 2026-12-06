using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Logistics.Application.AiAssistant;
using Logistics.Infrastructure.AiAssistant;
using Logistics.Infrastructure.AiAssistant.Gemini;
using Microsoft.Extensions.Options;

namespace Logistics.IntegrationTests.AiAssistant;

// Review-only instrumentation. All HTTP is handled locally; only synthetic data is used.
internal sealed class GeminiReviewProbe : HttpMessageHandler, IAiModel
{
    internal sealed record RequestSize(int ContentsChars, int ContentsBytes, int SystemChars, int ToolsChars,
        int BodyBytes, int Messages, int ToolResponses, int LatestToolResponseChars,
        IReadOnlyDictionary<string, int> ToolDefinitionChars);
    internal sealed record Attempt(int Logical, int Number, int? Status, long DurationMs, RequestSize Size);
    internal sealed record ToolTrace(string Name, string ArgumentsHash, string Outcome, int OutputChars);
    internal sealed record Logical(int Number, string Outcome, long DurationMs);
    public Func<int, int, JsonObject, HttpResponseMessage> Script { get; set; } = (_, _, _) => Reply(Say("Fixture"));
    public Func<int, int, CancellationToken, Task>? BeforeAttempt { get; set; }
    public List<Attempt> Attempts { get; } = [];
    public List<Logical> Calls { get; } = [];
    public List<ToolTrace> Tools { get; } = [];
    public List<AiInvocation> Records { get; } = [];
    public List<JsonObject> Bodies { get; } = []; // Memory only; never serialized to review evidence.
    public int LogicalCalls { get; private set; }
    public long? ProposalVersion { get; set; }
    public int? CardCount { get; set; }
    public int? PendingCards { get; set; }
    public int? CreatedRequests { get; set; }
    private readonly Stopwatch elapsed = Stopwatch.StartNew();
    private readonly GeminiModel adapter;
    public GeminiReviewProbe() => adapter = new(new HttpClient(this, false), Options.Create(new AiAssistantOptions
        { Enabled = true, ApiKey = "review-synthetic-placeholder-never-sent-to-network" }));
    public Task<AiModelReply> GenerateAsync(string system, JsonArray contents, IReadOnlyList<AiToolDefinition> tools, CancellationToken ct)
        => GenerateCoreAsync(system, contents, tools, null, ct);
    public Task<AiModelReply> GenerateObservedAsync(string system, JsonArray contents, IReadOnlyList<AiToolDefinition> tools,
        AiModelObservation observation, CancellationToken ct) => GenerateCoreAsync(system, contents, tools, observation, ct);
    private async Task<AiModelReply> GenerateCoreAsync(string system, JsonArray contents, IReadOnlyList<AiToolDefinition> tools,
        AiModelObservation? observation, CancellationToken ct)
    {
        var number = ++LogicalCalls; var timer = Stopwatch.StartNew();
        try
        {
            var reply = observation is null ? await adapter.GenerateAsync(system, contents, tools, ct)
                : await adapter.GenerateObservedAsync(system, contents, tools, observation, ct);
            Calls.Add(new(number, "Completed", timer.ElapsedMilliseconds)); return reply;
        }
        catch (Exception e)
        {
            Calls.Add(new(number, e is AiAssistantException ai ? ai.Code : e.GetType().Name, timer.ElapsedMilliseconds)); throw;
        }
    }
    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        Assert.Equal("generativelanguage.googleapis.com", request.RequestUri!.Host);
        var bytes = await request.Content!.ReadAsByteArrayAsync(ct);
        var body = JsonNode.Parse(bytes)!.AsObject(); Bodies.Add(body);
        var contents = body["contents"]!.AsArray();
        var responses = contents.OfType<JsonObject>().SelectMany(c => c["parts"]!.AsArray().OfType<JsonObject>())
            .Where(p => p["functionResponse"] is not null).ToArray();
        var tools = body["tools"] as JsonArray;
        var definitions = (tools?[0]?["functionDeclarations"] as JsonArray ?? []).OfType<JsonObject>()
            .ToDictionary(t => t["name"]!.GetValue<string>(), t => t.ToJsonString().Length);
        var size = new RequestSize(contents.ToJsonString().Length, Encoding.UTF8.GetByteCount(contents.ToJsonString()),
            body["systemInstruction"]!.ToJsonString().Length, tools?.ToJsonString().Length ?? 0, bytes.Length,
            contents.Count, responses.Length, responses.LastOrDefault()?.ToJsonString().Length ?? 0, definitions);
        var number = Attempts.Count + 1; var timer = Stopwatch.StartNew();
        try
        {
            if (BeforeAttempt is not null) await BeforeAttempt(LogicalCalls, number, ct);
            var result = Script(LogicalCalls, number, body);
            Attempts.Add(new(LogicalCalls, number, (int)result.StatusCode, timer.ElapsedMilliseconds, size)); return result;
        }
        catch { Attempts.Add(new(LogicalCalls, number, null, timer.ElapsedMilliseconds, size)); throw; }
    }
    public void TraceTool(string name, JsonElement args, JsonElement output) => Tools.Add(new(name,
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(args.GetRawText()))),
        output.TryGetProperty("error", out var error) ? error.GetString()! : "Completed", output.GetRawText().Length));
    public void Write(string scenario, int actions, int turns, string stop, object? details = null)
    {
        var directory = Environment.GetEnvironmentVariable("LOGISTICS_LOG36_REVIEW_OUTPUT");
        if (string.IsNullOrEmpty(directory)) return;
        Directory.CreateDirectory(directory);
        File.WriteAllText(Path.Combine(directory, scenario + ".json"), JsonSerializer.Serialize(new
        {
            scenario, synthetic = true, measurementScope = "Cumulative within this probe instance, including earlier steps described in details",
            adminActions = actions, turns, logicalModelCalls = LogicalCalls,
            httpAttempts = Attempts.Count, stop, durationMs = elapsed.ElapsedMilliseconds,
            proposalVersion = ProposalVersion, cards = CardCount, pendingCards = PendingCards, createdRequests = CreatedRequests,
            tokenSource = "Synthetic provider usage: promptTokenCount=123, candidatesTokenCount=17 per successful reply; not real tokens/cost",
            calls = Calls, attempts = Attempts, tools = Tools, records = Records, details
        }, new JsonSerializerOptions { WriteIndented = true }));
    }
    public static JsonObject Say(string text) => new() { ["role"] = "model", ["parts"] = new JsonArray(new JsonObject { ["text"] = text }) };
    public static JsonObject Function(string name, JsonObject args, int copies = 1) => new()
    {
        ["role"] = "model", ["parts"] = new JsonArray(Enumerable.Range(0, copies).Select(i => (JsonNode)new JsonObject
        { ["functionCall"] = new JsonObject { ["id"] = "synthetic-" + i, ["name"] = name, ["args"] = args.DeepClone() } }).ToArray())
    };
    public static HttpResponseMessage Reply(JsonObject content) => new(HttpStatusCode.OK)
    {
        Content = new StringContent(new JsonObject
        {
            ["candidates"] = new JsonArray(new JsonObject { ["finishReason"] = "STOP", ["content"] = content }),
            ["usageMetadata"] = new JsonObject { ["promptTokenCount"] = 123, ["candidatesTokenCount"] = 17 }
        }.ToJsonString(), Encoding.UTF8, "application/json")
    };
    public static HttpResponseMessage Status(int status, int waitSeconds = 0)
    {
        var response = new HttpResponseMessage((HttpStatusCode)status);
        response.Headers.RetryAfter = new RetryConditionHeaderValue(TimeSpan.FromSeconds(waitSeconds)); return response;
    }
}
