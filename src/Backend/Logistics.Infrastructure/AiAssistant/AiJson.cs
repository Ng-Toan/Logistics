using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Logistics.Infrastructure.AiAssistant;

internal static class AiJson
{
    public static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web)
    {
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        MaxDepth = 32,
        TypeInfoResolver = new System.Text.Json.Serialization.Metadata.DefaultJsonTypeInfoResolver()
    };
    public static string Write<T>(T value) => JsonSerializer.Serialize(value, Options);
    public static T Read<T>(string value) => JsonSerializer.Deserialize<T>(value, Options) ?? throw new JsonException();
    public static JsonElement Element<T>(T value) => JsonSerializer.SerializeToElement(value, Options);
    // jsonb normalizes whitespace/property order; reserialize the typed payload before hashing.
    public static string Hash(string text) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(
        Write(Read<Logistics.Contracts.TransportRequests.CreateTransportRequestDraftRequest>(text)))));
}
