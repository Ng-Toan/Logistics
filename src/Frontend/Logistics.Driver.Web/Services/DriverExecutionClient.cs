using System.Net.Http.Headers;
using System.Net.Http.Json;

namespace Logistics.Driver.Web.Services;

public sealed class DriverExecutionClient(HttpClient http)
{
    public async Task<HttpResponseMessage> SendAsync(string token, HttpMethod method, string path, object? body,
        HttpContent? content, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(method, "api/trip-execution" + path);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        request.Content = content ?? (body is null ? null : JsonContent.Create(body));
        return await http.SendAsync(request, ct);
    }

    public async Task<HttpResponseMessage> SendIncidentAsync(string token, HttpMethod method, string path, object? body, CancellationToken ct, HttpContent? content = null)
    {
        using var request = new HttpRequestMessage(method, "api/incidents" + path);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        request.Content = content ?? (body is null ? null : JsonContent.Create(body));
        return await http.SendAsync(request, ct);
    }
}
