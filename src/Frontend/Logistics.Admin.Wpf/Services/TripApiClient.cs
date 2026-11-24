using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Logistics.Contracts.Trips;

namespace Logistics.Admin.Wpf.Services;

internal sealed class TripApiClient(HttpClient http, IAuthenticationSession session) : ITripApiClient, IDirectAssignmentApiClient
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    public Task<IReadOnlyList<EligibleTripRequestResponse>> EligibleRequestsAsync(CancellationToken token = default)
        => SendAsync<IReadOnlyList<EligibleTripRequestResponse>>(HttpMethod.Get, "api/trips/eligible-requests", null, token);
    public Task<TripCreatePreviewResponse> PreviewAsync(long requestId, CancellationToken token = default)
        => SendAsync<TripCreatePreviewResponse>(HttpMethod.Get, $"api/trips/eligible-requests/{requestId}", null, token);
    public Task<IReadOnlyList<TripSummaryResponse>> ListAsync(CancellationToken token = default)
        => SendAsync<IReadOnlyList<TripSummaryResponse>>(HttpMethod.Get, "api/trips", null, token);
    public Task<TripDetailResponse> GetAsync(long id, CancellationToken token = default)
        => SendAsync<TripDetailResponse>(HttpMethod.Get, $"api/trips/{id}", null, token);
    public Task<TripDetailResponse> CreateAsync(CreateTripRequest input, CancellationToken token = default)
        => SendAsync<TripDetailResponse>(HttpMethod.Post, "api/trips", input, token);
    public Task<TripDetailResponse> UpdateTimeAsync(long id, UpdateTripTimeRequest input, CancellationToken token = default)
        => SendAsync<TripDetailResponse>(HttpMethod.Put, $"api/trips/{id}/planned-time", input, token);

    public async Task AssignAsync(long tripId, long driverId, CancellationToken token = default) =>
        _ = await SendAsync<System.Text.Json.JsonElement>(HttpMethod.Post, $"api/trips/{tripId}/assignments", new { DriverId = driverId }, token);

    private async Task<T> SendAsync<T>(HttpMethod method, string path, object? body, CancellationToken token)
    {
        var accessToken = session.AccessToken
            ?? throw new AuthenticationApiException("Phiên đăng nhập đã hết hạn. Vui lòng đăng nhập lại.");
        using var request = new HttpRequestMessage(method, path);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
        if (body is not null) request.Content = JsonContent.Create(body, options: JsonOptions);
        HttpResponseMessage response;
        try { response = await http.SendAsync(request, token); }
        catch (TaskCanceledException) when (!token.IsCancellationRequested)
        { throw new AuthenticationApiException("Máy chủ phản hồi quá lâu. Vui lòng thử lại."); }
        catch (HttpRequestException)
        { throw new AuthenticationApiException("Không thể kết nối tới API Logistics."); }
        using (response)
        {
            if (!response.IsSuccessStatusCode)
            {
                var message = $"Thao tác chuyến thất bại (HTTP {(int)response.StatusCode}).";
                try
                {
                    using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync(token));
                    if (json.RootElement.TryGetProperty("detail", out var detail)
                        && detail.ValueKind == JsonValueKind.String)
                        message = detail.GetString() ?? message;
                }
                catch (JsonException) { }
                throw new AuthenticationApiException(message, response.StatusCode);
            }
            return await response.Content.ReadFromJsonAsync<T>(JsonOptions, token)
                ?? throw new AuthenticationApiException("API trả về dữ liệu chuyến không hợp lệ.");
        }
    }
}
