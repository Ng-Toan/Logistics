using System.Net;
using System.Text.Json;
using Logistics.Application.Geospatial;
using Logistics.Domain.ValueObjects;

namespace Logistics.Infrastructure.Geospatial;

internal static class ProviderHttp
{
    public static async Task<T> ReadAsync<T>(HttpClient client, string path, bool osrm,
        Func<JsonElement, T> map, CancellationToken cancellationToken, Action<double>? responseReceived = null)
    {
        try
        {
            var start = System.Diagnostics.Stopwatch.GetTimestamp();
            using var response = await client.GetAsync(path, cancellationToken);
            responseReceived?.Invoke(System.Diagnostics.Stopwatch.GetElapsedTime(start).TotalMilliseconds);
            if (!response.IsSuccessStatusCode)
            {
                // OSRM returns NoRoute/NoSegment with HTTP 400 as well as in successful HTTP responses.
                if (osrm && response.StatusCode == HttpStatusCode.BadRequest)
                {
                    try
                    {
                        using var error = JsonDocument.Parse(await response.Content.ReadAsStringAsync(cancellationToken));
                        if (error.RootElement.ValueKind == JsonValueKind.Object && error.RootElement.TryGetProperty("code", out var code) &&
                            code.ValueKind == JsonValueKind.String && code.GetString() is "NoRoute" or "NoSegment" or "NoTable")
                            throw new GeoProviderException(GeoFailure.NoRoute);
                    }
                    catch (JsonException) { }
                }
                throw new GeoProviderException(GeoFailure.Http);
            }
            using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync(cancellationToken));
            return map(document.RootElement);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new GeoProviderException(GeoFailure.Timeout);
        }
        catch (HttpRequestException) { throw new GeoProviderException(GeoFailure.Connection); }
        catch (Exception exception) when (exception is JsonException or InvalidOperationException or
            KeyNotFoundException or FormatException or ArgumentException or OverflowException)
        {
            throw new GeoProviderException(GeoFailure.InvalidResponse);
        }
    }

    public static GeoCoordinate ReadCoordinate(JsonElement pair)
    {
        if (pair.ValueKind != JsonValueKind.Array || pair.GetArrayLength() != 2) throw new JsonException();
        return new(pair[1].GetDouble(), pair[0].GetDouble());
    }

    public static string? Text(JsonElement obj, string name) =>
        obj.TryGetProperty(name, out var value) && value.ValueKind != JsonValueKind.Null ? value.GetString() : null;
}
