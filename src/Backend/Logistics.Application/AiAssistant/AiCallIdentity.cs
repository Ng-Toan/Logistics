using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Logistics.Application.AiAssistant;

// Random per-turn key is never persisted; no dictionary-searchable customer arguments.
public sealed class AiCallIdentity
{
    private readonly byte[] key = RandomNumberGenerator.GetBytes(32);
    public string Fingerprint(string value) => Convert.ToHexString(HMACSHA256.HashData(key, Encoding.UTF8.GetBytes(value)));
    public string Arguments(JsonElement value)
    {
        using var memory = new MemoryStream(); using (var writer = new Utf8JsonWriter(memory)) Write(writer, value);
        return Fingerprint(Encoding.UTF8.GetString(memory.ToArray()));
    }
    private static void Write(Utf8JsonWriter writer, JsonElement value)
    {
        if (value.ValueKind == JsonValueKind.Object)
        {
            writer.WriteStartObject();
            foreach (var p in value.EnumerateObject().OrderBy(p => p.Name, StringComparer.Ordinal)) { writer.WritePropertyName(p.Name); Write(writer, p.Value); }
            writer.WriteEndObject();
        }
        else if (value.ValueKind == JsonValueKind.Array)
        { writer.WriteStartArray(); foreach (var child in value.EnumerateArray()) Write(writer, child); writer.WriteEndArray(); }
        else if (value.ValueKind == JsonValueKind.Number && value.TryGetDecimal(out var number))
            writer.WriteRawValue(number.ToString("G29", CultureInfo.InvariantCulture));
        else value.WriteTo(writer);
    }
}
