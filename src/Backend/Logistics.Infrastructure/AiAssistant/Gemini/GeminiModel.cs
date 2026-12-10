using System.Diagnostics;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using Logistics.Application.AiAssistant;
using Logistics.Contracts.AiAssistant;
using Microsoft.Extensions.Options;

namespace Logistics.Infrastructure.AiAssistant.Gemini;

public sealed class GeminiModel(HttpClient http, IOptions<AiAssistantOptions> options) : IAiModel
{
    public Task<AiModelReply> GenerateAsync(string system, JsonArray contents, IReadOnlyList<AiToolDefinition> tools, CancellationToken ct)
        => GenerateCoreAsync(system, contents, tools, null, ct);
    public Task<AiModelReply> GenerateObservedAsync(string system, JsonArray contents, IReadOnlyList<AiToolDefinition> tools,
        AiModelObservation observation, CancellationToken ct) => GenerateCoreAsync(system, contents, tools, observation, ct);
    private async Task<AiModelReply> GenerateCoreAsync(string system, JsonArray contents, IReadOnlyList<AiToolDefinition> tools,
        AiModelObservation? observation, CancellationToken ct)
    {
        var config = options.Value; if (!config.Ready) throw new AiAssistantException("Disabled");
        var maxOutputTokens = config.MaxOutputTokens;
        var body = new Dictionary<string, object>
        {
            ["systemInstruction"] = new { parts = new[] { new { text = system } } },
            ["contents"] = contents
        };
        var generationConfig = new Dictionary<string, object> { ["maxOutputTokens"] = maxOutputTokens, ["temperature"] = 0.2 };
        if (observation?.ResponseJsonSchema is { } schema)
        {
            generationConfig["responseMimeType"] = "application/json";
            generationConfig["responseJsonSchema"] = schema;
        }
        else
        {
            body["tools"] = new[] { new { functionDeclarations = tools.Select(t => new
                { name = t.Name, description = t.Description, parametersJsonSchema = t.Schema }).ToArray() } };
        }
        body["generationConfig"] = generationConfig;
        AiProviderRequestDetails? requestDiagnostic = null;
        try { requestDiagnostic = GeminiRequestDiagnostics.Read(contents, tools, observation); }
        catch { /* Shape diagnostics must never change generation or recovery behavior. */ }
        async Task Emit(AiInvocation value)
        {
            if (observation is null) return;
            try { await observation.Record(value with { TurnId = observation.TurnId, CallId = observation.CallId, CallOrdinal = observation.Ordinal }); }
            catch { /* Diagnostic persistence must not fail generation. */ }
        }
        for (var attempt = 1; attempt <= 2; attempt++)
        {
            ct.ThrowIfCancellationRequested();
            using var request = new HttpRequestMessage(HttpMethod.Post, $"https://generativelanguage.googleapis.com/v1beta/models/{config.Model}:generateContent");
            request.Headers.Add("x-goog-api-key", config.ApiKey); request.Content = JsonContent.Create(body, options: AiJson.Options);
            var id = Guid.NewGuid(); var started = DateTimeOffset.UtcNow; var timer = Stopwatch.StartNew();
            int? status = null, bytes = null, input = null, output = null, total = null, thoughts = null, cached = null;
            var diagnostic = new AiProviderResponseDetails(maxOutputTokens, "NoResponseBody",
                ResponseMode: observation?.ResponseJsonSchema.HasValue == true ? "StructuredJson" : null) { Request = requestDiagnostic };
            var code = "Completed"; var retry = false; double? retryAfter = null; var sent = false;
            TimeSpan delay = TimeSpan.Zero;
            try
            {
                ct.ThrowIfCancellationRequested();
                // The counter means SendAsync was initiated, never a claim that Google received it.
                var sending = http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct); sent = true;
                await Emit(new("HttpStart", config.Model, "Started", 0, AttemptId: id, AttemptOrdinal: attempt, StartedAt: started));
                using var response = await sending; status = (int)response.StatusCode;
                if (response.Headers.RetryAfter is { } after)
                    retryAfter = Math.Max(0, (after.Delta ?? (after.Date!.Value - DateTimeOffset.UtcNow)).TotalSeconds);
                code = response.StatusCode == HttpStatusCode.TooManyRequests ? "ProviderRateLimited" : "ProviderUnavailable";
                if ((status is 429 or 502 or 503) && attempt == 1 && (retryAfter ?? 1) <= 10)
                { retry = true; delay = TimeSpan.FromSeconds(retryAfter ?? 1); }
                else
                {
                    if (!response.IsSuccessStatusCode) throw new AiAssistantException(code) { HttpStatus = status, RetryAfterSeconds = retryAfter };
                    diagnostic = diagnostic with { Category = "ReadingBody" };
                    await using var stream = await response.Content.ReadAsStreamAsync(ct);
                    using var buffer = new MemoryStream(); var chunk = new byte[8192]; int count;
                    while ((count = await stream.ReadAsync(chunk, ct)) > 0)
                    {
                        bytes = (int)buffer.Length + count;
                        if (bytes > 256000)
                        {
                            diagnostic = diagnostic with { Category = "ResponseByteLimit" };
                            throw new AiAssistantException("ProviderOutputLimit") { HttpStatus = status };
                        }
                        buffer.Write(chunk, 0, count);
                    }
                    bytes = (int)buffer.Length;
                    diagnostic = diagnostic with { Category = "InvalidJson" };
                    var parsed = JsonNode.Parse(buffer.ToArray());
                    diagnostic = diagnostic with { Category = "InvalidEnvelope" };
                    if (parsed is not JsonObject json) throw new AiAssistantException("InvalidModelOutput") { HttpStatus = status };
                    var usage = json["usageMetadata"] as JsonObject;
                    input = ReadCount(usage?["promptTokenCount"]);
                    output = ReadCount(usage?["candidatesTokenCount"]);
                    total = ReadCount(usage?["totalTokenCount"]);
                    thoughts = ReadCount(usage?["thoughtsTokenCount"]);
                    cached = ReadCount(usage?["cachedContentTokenCount"]);

                    var candidates = json["candidates"] as JsonArray;
                    var block = SafeBlockReason(ReadString((json["promptFeedback"] as JsonObject)?["blockReason"]));
                    diagnostic = diagnostic with { CandidateCount = candidates?.Count ?? 0, PromptBlockReason = block };
                    if (json["candidates"] is not null && candidates is null)
                        throw new AiAssistantException("InvalidModelOutput") { HttpStatus = status };
                    if (candidates is null or { Count: 0 })
                    {
                        diagnostic = diagnostic with { Category = block is null ? "NoCandidate" : "PromptBlocked" };
                        throw new AiAssistantException("InvalidModelOutput") { HttpStatus = status };
                    }
                    if (candidates[0] is not JsonObject candidate)
                        throw new AiAssistantException("InvalidModelOutput") { HttpStatus = status };
                    var finishReason = ReadString(candidate["finishReason"]);
                    var content = candidate["content"] as JsonObject;
                    var parts = content?["parts"] as JsonArray;
                    var calls = parts?.OfType<JsonObject>().Where(p => p["functionCall"] is not null).ToArray();
                    diagnostic = diagnostic with
                    {
                        CandidateIndex = ReadCount(candidate["index"]),
                        FinishReason = SafeFinishReason(finishReason),
                        HasFinishMessage = !string.IsNullOrEmpty(ReadString(candidate["finishMessage"])),
                        FinishMessageToolHint = GeminiRequestDiagnostics.ToolHint(candidate["finishMessage"], tools),
                        PartCount = parts?.Count,
                        FunctionCallCount = calls?.Length,
                        ThoughtSignatureCount = parts?.OfType<JsonObject>().Count(p => p["thoughtSignature"] is not null)
                    };
                    if (finishReason is not (null or "STOP"))
                    {
                        diagnostic = diagnostic with { Category = FinishCategory(diagnostic.FinishReason) };
                        throw new AiAssistantException("IncompleteModelOutput") { HttpStatus = status };
                    }
                    if (candidate["finishReason"] is not null && finishReason is null)
                        throw new AiAssistantException("InvalidModelOutput") { HttpStatus = status };
                    if (content is null || parts is null or { Count: 0 })
                    {
                        diagnostic = diagnostic with { Category = content is null ? "MissingContent" : "MissingParts" };
                        throw new AiAssistantException("InvalidModelOutput") { HttpStatus = status };
                    }
                    // Arguments still go through the orchestrator and MCP validation.
                    if (calls!.Any(part => part["functionCall"] is not JsonObject function || ReadString(function["name"]) is null))
                    {
                        diagnostic = diagnostic with { Category = "InvalidFunctionCall" };
                        throw new AiAssistantException("InvalidModelOutput") { HttpStatus = status };
                    }
                    diagnostic = diagnostic with { Category = "Content" };
                    code = "Completed"; return new(content.DeepClone().AsObject(), input, output);
                }
            }
            catch (AiAssistantException error) { code = error.Code; throw; }
            catch (OperationCanceledException) { code = ct.IsCancellationRequested ? "Cancelled" : "Timeout"; throw; }
            catch (HttpRequestException) { code = "Network"; throw new AiAssistantException(code) { HttpStatus = status }; }
            catch (Exception e) when (e is JsonException or InvalidOperationException or FormatException or OverflowException)
            { code = "InvalidModelOutput"; throw new AiAssistantException(code) { HttpStatus = status }; }
            finally
            {
                if (sent) await Emit(new("Http", config.Model, retry ? "Retry" : code == "Completed" ? "Completed" : "Failed",
                    timer.ElapsedMilliseconds, input, output, AttemptId: id, AttemptOrdinal: attempt, StartedAt: started,
                    HttpStatus: status, Code: code, WillRetry: retry, RetryAfterSeconds: retryAfter, OutputBytes: bytes,
                    TotalTokens: total, ThoughtTokens: thoughts, CachedTokens: cached, ProviderResponse: diagnostic));
            }
            var waiting = Stopwatch.StartNew(); var waitCode = "Completed";
            try { await Task.Delay(delay, ct); }
            catch (OperationCanceledException) { waitCode = "Cancelled"; throw; }
            finally { await Emit(new("RetryWait", config.Model, waitCode, waiting.ElapsedMilliseconds,
                AttemptId: id, AttemptOrdinal: attempt, Code: retryAfter.HasValue ? "RetryAfter" : "DefaultBackoff",
                WaitMs: waiting.ElapsedMilliseconds, RetryAfterSeconds: retryAfter, BackoffSeconds: delay.TotalSeconds)); }
        }
        throw new AiAssistantException("ProviderUnavailable");
    }

    private static int? ReadCount(JsonNode? node) =>
        node is JsonValue value && value.TryGetValue<int>(out var count) && count >= 0 ? count : null;

    private static string? ReadString(JsonNode? node) =>
        node is JsonValue value && value.TryGetValue<string>(out var text) ? text : null;

    // Only documented enum values can be persisted. Provider text can echo arbitrary data.
    private static string? SafeFinishReason(string? reason) => reason switch
    {
        null => null,
        "STOP" or "MAX_TOKENS" or "SAFETY" or "RECITATION" or "LANGUAGE" or "OTHER" or "BLOCKLIST" or
        "PROHIBITED_CONTENT" or "SPII" or "MALFORMED_FUNCTION_CALL" or "UNEXPECTED_TOOL_CALL" or
        "TOO_MANY_TOOL_CALLS" or "MISSING_THOUGHT_SIGNATURE" or "MALFORMED_RESPONSE" or "FINISH_REASON_UNSPECIFIED" or
        "IMAGE_SAFETY" or "IMAGE_PROHIBITED_CONTENT" or "IMAGE_OTHER" or "IMAGE_RECITATION" or "NO_IMAGE" or
        "ESCALATION" or "PUP_LIMITED_DISABLED" or "CONTINUATION" => reason,
        _ => "UNKNOWN"
    };

    private static string? SafeBlockReason(string? reason) => reason switch
    {
        null or "BLOCK_REASON_UNSPECIFIED" => null,
        "SAFETY" or "OTHER" or "BLOCKLIST" or "PROHIBITED_CONTENT" or "IMAGE_SAFETY" => reason,
        _ => "UNKNOWN"
    };

    private static string FinishCategory(string? reason) => reason switch
    {
        "MAX_TOKENS" or "CONTINUATION" => "OutputTruncated",
        "MALFORMED_FUNCTION_CALL" or "UNEXPECTED_TOOL_CALL" or "MISSING_THOUGHT_SIGNATURE" or
        "TOO_MANY_TOOL_CALLS" => "ProviderToolCallStopped",
        "SAFETY" or "BLOCKLIST" or "PROHIBITED_CONTENT" or "SPII" or "RECITATION" or "IMAGE_SAFETY" or
        "IMAGE_PROHIBITED_CONTENT" or "IMAGE_RECITATION" or "ESCALATION" => "CandidateFiltered",
        _ => "ProviderStopped"
    };
}
