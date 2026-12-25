using System.Buffers;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using Logistics.Contracts.AuditLogs;

namespace Logistics.Infrastructure.AuditLogs;

public static class AuditMetadataRedactor
{
    private static readonly string[] SensitiveKeyFragments =
    [
        "password",
        "token",
        "secret",
        "hash",
        "apikey",
        "authorization",
        "cookie",
        "protectedpayload",
        "privatekey"
    ];

    private static readonly JsonWriterOptions WriterOptions = new()
    {
        Indented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    public static string? RedactToPrettyJson(JsonDocument? metadata)
    {
        if (metadata is null)
        {
            return null;
        }

        try
        {
            var buffer = new ArrayBufferWriter<byte>();
            using (var writer = new Utf8JsonWriter(buffer, WriterOptions))
            {
                WriteElement(writer, metadata.RootElement, depth: 0);
            }

            return Encoding.UTF8.GetString(buffer.WrittenSpan);
        }
        catch
        {
            return AuditLogQueryConstants.RedactionFallback;
        }
    }

    public static bool IsSensitiveKey(string propertyName)
    {
        if (string.IsNullOrEmpty(propertyName))
        {
            return false;
        }

        var normalizedBuilder = new StringBuilder(propertyName.Length);
        foreach (var ch in propertyName)
        {
            if (ch is '_' or '-' || char.IsWhiteSpace(ch))
            {
                continue;
            }

            normalizedBuilder.Append(char.ToLowerInvariant(ch));
        }

        var normalized = normalizedBuilder.ToString();
        foreach (var fragment in SensitiveKeyFragments)
        {
            if (normalized.Contains(fragment, StringComparison.Ordinal))
            {
                return true;
            }
        }

        return false;
    }

    private static void WriteElement(Utf8JsonWriter writer, JsonElement element, int depth)
    {
        if (depth > AuditLogQueryConstants.MaxMetadataDepth)
        {
            throw new InvalidOperationException("Metadata nesting exceeds the maximum allowed depth.");
        }

        switch (element.ValueKind)
        {
            case JsonValueKind.Object:
                writer.WriteStartObject();
                foreach (var property in element.EnumerateObject())
                {
                    writer.WritePropertyName(property.Name);
                    if (IsSensitiveKey(property.Name))
                    {
                        writer.WriteStringValue(AuditLogQueryConstants.RedactedValue);
                    }
                    else
                    {
                        WriteElement(writer, property.Value, depth + 1);
                    }
                }

                writer.WriteEndObject();
                break;

            case JsonValueKind.Array:
                writer.WriteStartArray();
                foreach (var item in element.EnumerateArray())
                {
                    WriteElement(writer, item, depth + 1);
                }

                writer.WriteEndArray();
                break;

            default:
                element.WriteTo(writer);
                break;
        }
    }
}
