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
        if (!response.IsSuccessStatusCode) throw new Logistics.Driver.Web.Services.DriverApiException(response.StatusCode, "GPS chưa được backend xác nhận.");
        return await System.Net.Http.Json.HttpContentJsonExtensions.ReadFromJsonAsync<DriverLocationUpdated>(response.Content, cancellationToken)
            ?? throw new System.Net.Http.HttpRequestException("GPS response invalid.");
    }
}
