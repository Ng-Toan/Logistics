using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Logistics.Contracts.Drivers;

namespace Logistics.Admin.Wpf.Services;

internal sealed class DriverApiClient(HttpClient httpClient, IAuthenticationSession session) : IDriverApiClient
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    public Task<IReadOnlyList<DriverListItemResponse>> GetDriversAsync(CancellationToken cancellationToken = default) =>
        SendAsync<IReadOnlyList<DriverListItemResponse>>(HttpMethod.Get, "api/drivers", null, cancellationToken);
    public Task<IReadOnlyList<VehicleTypeOptionResponse>> GetVehicleTypesAsync(CancellationToken cancellationToken = default) =>
        SendAsync<IReadOnlyList<VehicleTypeOptionResponse>>(HttpMethod.Get, "api/drivers/vehicle-types", null, cancellationToken);
    public Task<DriverDetailResponse> GetDriverAsync(long id, CancellationToken cancellationToken = default) =>
        SendAsync<DriverDetailResponse>(HttpMethod.Get, $"api/drivers/{id}", null, cancellationToken);
    public Task<DriverCreatedResponse> CreateAsync(CreateDriverRequest request, CancellationToken cancellationToken = default) =>
        SendAsync<DriverCreatedResponse>(HttpMethod.Post, "api/drivers", request, cancellationToken);
    public Task<DriverDetailResponse> UpdateAsync(long id, UpdateDriverRequest request, CancellationToken cancellationToken = default) =>
        SendAsync<DriverDetailResponse>(HttpMethod.Put, $"api/drivers/{id}", request, cancellationToken);
    public Task<DriverAccountActionResponse> LockAsync(long id, LockDriverAccountRequest request, CancellationToken cancellationToken = default) =>
        SendAsync<DriverAccountActionResponse>(HttpMethod.Post, $"api/drivers/{id}/lock", request, cancellationToken);
    public Task<DriverAccountActionResponse> UnlockAsync(long id, UnlockDriverAccountRequest request, CancellationToken cancellationToken = default) =>
        SendAsync<DriverAccountActionResponse>(HttpMethod.Post, $"api/drivers/{id}/unlock", request, cancellationToken);
    public Task<DriverDetailResponse> SetReadinessAsync(long id, bool isReady, CancellationToken cancellationToken = default) =>
        SendAsync<DriverDetailResponse>(HttpMethod.Put, $"api/drivers/{id}/readiness", new SetDriverReadinessRequest { IsReady = isReady }, cancellationToken);

    private async Task<T> SendAsync<T>(HttpMethod method, string path, object? body, CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(method, path);
        var token = session.AccessToken ?? throw new AuthenticationApiException("Phiên đăng nhập không còn hợp lệ. Vui lòng đăng nhập lại.");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        if (body is not null) request.Content = JsonContent.Create(body, options: JsonOptions);
        HttpResponseMessage response;
        try { response = await httpClient.SendAsync(request, cancellationToken); }
        catch (TaskCanceledException) when (!cancellationToken.IsCancellationRequested) { throw new AuthenticationApiException("Máy chủ phản hồi quá lâu. Vui lòng thử lại."); }
        catch (HttpRequestException) { throw new AuthenticationApiException("Không thể kết nối tới API Logistics."); }
        using (response)
        {
            if (!response.IsSuccessStatusCode)
            {
                var message = $"API trả về {(int)response.StatusCode}.";
                try
                {
                    using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync(cancellationToken));
                    if (doc.RootElement.TryGetProperty("detail", out var detail)) message = detail.GetString() ?? message;
                    else if (doc.RootElement.TryGetProperty("errors", out var errors))
                        message = errors.EnumerateObject().SelectMany(p => p.Value.EnumerateArray()).Select(x => x.GetString()).FirstOrDefault(x => !string.IsNullOrWhiteSpace(x)) ?? message;
                }
                catch (JsonException) { }
                throw new AuthenticationApiException(message, response.StatusCode);
            }
            return await response.Content.ReadFromJsonAsync<T>(JsonOptions, cancellationToken)
                ?? throw new AuthenticationApiException("API trả về dữ liệu không hợp lệ.", response.StatusCode);
        }
    }
}
