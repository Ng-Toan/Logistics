using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Logistics.Application.AiAssistant;
using Logistics.Contracts.AiAssistant;

namespace Logistics.Infrastructure.AiAssistant.Gemini;

// Shape metadata only. Never persist contents, function arguments, signatures, or thought text.
internal static class GeminiRequestDiagnostics
{
    public static AiProviderRequestDetails Read(JsonArray contents, IReadOnlyList<AiToolDefinition> tools, AiModelObservation? observation)
    {
        var pending = new Dictionary<string, int>(StringComparer.Ordinal);
        var calls = 0; var responses = 0; var orphan = 0; var thoughts = 0; var signatures = 0;
        foreach (var part in contents.OfType<JsonObject>().SelectMany(c => (c["parts"] as JsonArray ?? []).OfType<JsonObject>()))
        {
            if (part["thought"] is JsonValue thought && thought.TryGetValue<bool>(out var flag) && flag) thoughts++;
            if (part["thoughtSignature"] is not null) signatures++;
            if (part["functionCall"] is JsonObject call)
            {
                calls++; var name = Name(call); pending[name] = pending.GetValueOrDefault(name) + 1;
            }
            if (part["functionResponse"] is JsonObject response)
            {
                responses++; var name = Name(response);
                if (pending.GetValueOrDefault(name) > 0) pending[name]--; else orphan++;
            }
        }
        var names = tools.Select(t => t.Name).Where(SafeName).Take(32).ToArray();
        var schema = JsonSerializer.SerializeToUtf8Bytes(new { Tools = tools.Select(t => new { t.Name, t.Schema }), observation?.ResponseJsonSchema });
        var stage = observation?.Stage is "Initial" or "Correction" or "StructuredDraftRecovery" ? observation.Stage : "Unknown";
        return new("gemini-diag-v1", typeof(GeminiModel).Assembly.ManifestModule.ModuleVersionId.ToString("N"),
            Convert.ToHexString(SHA256.HashData(schema)), stage, names, contents.Count, calls, responses, orphan,
            pending.Values.Sum(), thoughts, signatures, observation?.Context);
    }

    public static string? ToolHint(JsonNode? message, IReadOnlyList<AiToolDefinition> tools)
    {
        if (message is not JsonValue value || !value.TryGetValue<string>(out var text) || text.Length > 4096) return null;
        try
        {
            var matches = tools.Select(t => t.Name).Where(SafeName).Where(name => Regex.IsMatch(text,
                @"(?<![a-zA-Z0-9_])" + Regex.Escape(name) + @"\s*\(", RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(25))).Take(2).ToArray();
            return matches.Length == 1 ? matches[0] : null;
        }
        catch (RegexMatchTimeoutException) { return null; }
    }
    private static bool SafeName(string name) => Regex.IsMatch(name, "^[a-z][a-z0-9_]{0,63}$", RegexOptions.CultureInvariant);
    private static string Name(JsonObject call) => call["name"] is JsonValue n && n.TryGetValue<string>(out var name) ? name : "";
}
