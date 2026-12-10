using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Logistics.Contracts.TransportRequests;

namespace Logistics.Infrastructure.AiAssistant.Mcp;

// Only the model adapter accepts local references. WPF, persisted proposals, receipts,
// cargo linkage and the shared business writer continue to use canonical UUIDs.
internal static class AiProposalReferences
{
    internal static CreateTransportRequestDraftRequest Read(JsonElement arguments, Guid conversation,
        CreateTransportRequestDraftRequest? current = null)
    {
        AiProposalToolInput.Check(arguments);
        var payload = JsonNode.Parse(arguments.GetProperty("payload").GetRawText())!.AsObject();
        var stopKeys = current?.Stops.Select(s => s.ClientKey).ToHashSet() ?? [];
        var lotKeys = current?.CargoLots.Select(l => l.ClientKey).ToHashSet() ?? [];
        var stops = new Dictionary<string, Guid>(StringComparer.Ordinal);
        var assigned = new HashSet<Guid>();
        foreach (var (stop, index) in Rows("stops").Select((row, index) => (row, index)))
        {
            var reference = stop["clientKey"]!.GetValue<string>();
            var key = Resolve(reference, "stop", stopKeys);
            if (!assigned.Add(key)) throw Duplicate("stops", index);
            stops.Add(reference, key); stop["clientKey"] = key;
        }
        assigned.Clear();
        foreach (var (lot, index) in Rows("cargoLots").Select((row, index) => (row, index)))
        {
            var key = Resolve(lot["clientKey"]!.GetValue<string>(), "lot", lotKeys);
            if (!assigned.Add(key)) throw Duplicate("cargoLots", index);
            lot["clientKey"] = key;
            foreach (var field in new[] { "pickupStopKey", "deliveryStopKey" })
                if (lot[field] is JsonValue reference) lot[field] = stops[reference.GetValue<string>()];
        }
        // Existing exact-decimal/date converters and business validators remain authoritative.
        return AiJson.Read<CreateTransportRequestDraftRequest>(payload.ToJsonString());

        IEnumerable<JsonObject> Rows(string name) => payload[name] is JsonArray array ? array.OfType<JsonObject>() : [];
        Guid Resolve(string reference, string kind, HashSet<Guid> existing)
        {
            if (Guid.TryParse(reference, out var key) && existing.Contains(key)) return key;
            // Scoped, deterministic allocation keeps validation, retries and repeated preparations
            // stable without a mapping table, and cannot import a UUID from another conversation.
            var bytes = SHA256.HashData(Encoding.UTF8.GetBytes($"logistics-ai-ref-v1\n{conversation:N}\n{kind}\n{reference}"));
            bytes[6] = (byte)((bytes[6] & 0x0f) | 0x80); // UUID v8, RFC variant.
            bytes[8] = (byte)((bytes[8] & 0x3f) | 0x80);
            return new Guid(bytes.AsSpan(0, 16), bigEndian: true);
        }
        static AiToolArgumentsException Duplicate(string group, int index) => new($"$.payload.{group}[{index}].clientKey",
            "Hai tham chiếu đang trỏ tới cùng một dòng; giữ một tham chiếu duy nhất cho mỗi dòng.", "DuplicateReference");
    }
}
