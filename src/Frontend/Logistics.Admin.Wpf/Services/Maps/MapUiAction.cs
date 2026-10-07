using System.Text.Json;
namespace Logistics.Admin.Wpf.Services.Maps;

public sealed record MapUiAction(string Action, Guid ActionId, Guid? Id = null,
    long Revision = 0, long Sequence = 0, string? Name = null, string? Kind = null);

public static class MapUiActionParser
{
    private static readonly HashSet<string> Actions = ["toggle-pick", "escape", "draft-update", "draft-add", "draft-cancel", "point-open", "rename", "delete", "retry-area", "move-up", "move-down"];
    public static bool TryParse(string source, string json, out MapUiAction? action)
    {
        action = null;
        if (!MapInteractionMessage.IsSource(source) || json.Length > 12000) return false;
        try
        {
            using var doc = JsonDocument.Parse(json);
            var r = doc.RootElement;
            if (r.ValueKind != JsonValueKind.Object || !r.TryGetProperty("type", out var t) || t.ValueKind != JsonValueKind.String || t.GetString() != "action"
                || !r.TryGetProperty("action", out var a) || a.ValueKind != JsonValueKind.String || !Actions.Contains(a.GetString()!)
                || !r.TryGetProperty("actionId", out var token) || token.ValueKind != JsonValueKind.String || !Guid.TryParse(token.GetString(), out var actionId) || actionId == Guid.Empty) return false;
            Guid? id = null;
            if (r.TryGetProperty("id", out var i)) { if (i.ValueKind != JsonValueKind.String || !Guid.TryParse(i.GetString(), out var v) || v == Guid.Empty) return false; id = v; }
            long revision = 0, sequence = 0;
            if (r.TryGetProperty("revision", out var rev) && (rev.ValueKind != JsonValueKind.Number || !rev.TryGetInt64(out revision) || revision < 0)) return false;
            if (r.TryGetProperty("sequence", out var seq) && (seq.ValueKind != JsonValueKind.Number || !seq.TryGetInt64(out sequence) || sequence < 0)) return false;
            string? name = null, kind = null;
            if (r.TryGetProperty("name", out var n)) { if (n.ValueKind != JsonValueKind.String || (name = n.GetString())!.Length > 1000) return false; }
            if (r.TryGetProperty("kind", out var k) && k.ValueKind != JsonValueKind.Null) { if (k.ValueKind != JsonValueKind.String || (kind = k.GetString()) is not ("Pickup" or "Delivery")) return false; }
            var verb = a.GetString()!;
            if (verb is not ("toggle-pick" or "escape") && id is null) return false;
            if (verb.StartsWith("draft-", StringComparison.Ordinal) && revision == 0) return false;
            action = new(verb, actionId, id, revision, sequence, name, kind); return true;
        }
        catch (JsonException) { return false; }
    }
}
