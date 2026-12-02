using Logistics.Contracts.Realtime;
using Microsoft.AspNetCore.SignalR;
using Microsoft.AspNetCore.SignalR.Client;

namespace Logistics.Driver.Web.Services;

// The browser only talks to Driver Web. The Backend access token stays in the server session.
public sealed class DriverGpsClient(IConfiguration configuration, IHttpClientFactory clients)
{
    public async Task<DriverLocationUpdated> SendAsync(string accessToken, DriverLocationRequest location,
        CancellationToken cancellationToken)
    {
        var baseUrl = configuration["Api:BaseUrl"]
            ?? throw new InvalidOperationException("Api:BaseUrl chưa được cấu hình.");
        using var request = new System.Net.Http.HttpRequestMessage(System.Net.Http.HttpMethod.Post,
            new Uri(new Uri(baseUrl, UriKind.Absolute), "api/realtime/location"));
        request.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", accessToken);
        request.Content = System.Net.Http.Json.JsonContent.Create(location);
        using var response = await clients.CreateClient("DriverGps").SendAsync(request, cancellationToken);
        if (!response.IsSuccessStatusCode)
        {
            var message = "GPS chưa được backend xác nhận.";
            if ((int)response.StatusCode < 500)
            {
                try
                {
                    using var problem = System.Text.Json.JsonDocument.Parse(await response.Content.ReadAsStringAsync(cancellationToken));
                    if (problem.RootElement.TryGetProperty("detail", out var detail) && detail.ValueKind == System.Text.Json.JsonValueKind.String)
                        message = detail.GetString() ?? message;
                }
                catch (System.Text.Json.JsonException) { }
            }
            throw new DriverApiException(response.StatusCode, message);
        }
        return await System.Net.Http.Json.HttpContentJsonExtensions.ReadFromJsonAsync<DriverLocationUpdated>(response.Content, cancellationToken)
            ?? throw new System.Net.Http.HttpRequestException("GPS response invalid.");
    }
}
