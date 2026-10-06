using System.Net.Http;
using System.Text.Json;

namespace Logistics.Admin.Wpf.Services;

internal sealed record ApiProblemDetails(string? Detail, string? FirstValidationError, string? Code)
{
    public static async Task<ApiProblemDetails> ReadAsync(HttpResponseMessage response, CancellationToken cancellationToken)
    {
        try
        {
            using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync(cancellationToken));
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return new(null, null, null);
            string? ReadString(string name) => root.TryGetProperty(name, out var value)
                && value.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(value.GetString()) ? value.GetString() : null;
            string? validation = null;
            if (root.TryGetProperty("errors", out var errors) && errors.ValueKind == JsonValueKind.Object)
                foreach (var property in errors.EnumerateObject())
                    if (property.Value.ValueKind == JsonValueKind.Array && property.Value.GetArrayLength() > 0
                        && property.Value[0].ValueKind == JsonValueKind.String)
                    { validation = property.Value[0].GetString(); break; }
            return new(ReadString("detail"), validation, ReadString("code"));
        }
        catch (JsonException) { return new(null, null, null); }
    }
}
