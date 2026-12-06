using System.Text.Json;
using System.Text.Json.Serialization;

namespace Logistics.Infrastructure.AiAssistant;

// Older workflow JSON can contain intent flags. Only the lookup selection is still used.
internal sealed record AiWorkflow(long? ViewedCustomerId = null)
{
    private static readonly JsonSerializerOptions LegacyOptions = new(AiJson.Options)
        { UnmappedMemberHandling = JsonUnmappedMemberHandling.Skip };

    internal static AiWorkflow Read(string json) => JsonSerializer.Deserialize<AiWorkflow>(json, LegacyOptions) ?? new();
}