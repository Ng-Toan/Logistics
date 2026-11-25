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
        => SendAsync<TripDetailResponse>(HttpMethod.Post, "api/trips", input, token, true);
    public Task<TripDetailResponse> UpdateTimeAsync(long id, UpdateTripTimeRequest input, CancellationToken token = default)
        => SendAsync<TripDetailResponse>(HttpMethod.Put, $"api/trips/{id}/planned-time", input, token, true);

    public Task<PlanningResult> PlanningPreviewAsync(long id, CancellationToken token = default)
        => SendAsync<PlanningResult>(HttpMethod.Post, $"api/trips/{id}/planning-preview", null, token);
    public Task<TripPlanningReadResponse> PlanningAsync(long id, CancellationToken token = default)
        => SendAsync<TripPlanningReadResponse>(HttpMethod.Get, $"api/trips/{id}/planning", null, token);
    public Task<PlanningResult> ApplyPlanningAsync(long id, ApplyTripPlanInput input, CancellationToken token = default)
        => SendAsync<PlanningResult>(HttpMethod.Put, $"api/trips/{id}/planning", input, token, true);
    public Task<IReadOnlyList<DriverPlanningResult>> CandidatesAsync(long id, CancellationToken token = default)
        => SendAsync<IReadOnlyList<DriverPlanningResult>>(HttpMethod.Get, $"api/trips/{id}/assignment-candidates", null, token);
    public Task<IReadOnlyList<TripAssignmentHistory>> AssignmentHistoryAsync(long id, CancellationToken token = default)
        => SendAsync<IReadOnlyList<TripAssignmentHistory>>(HttpMethod.Get, $"api/trips/{id}/assignments", null, token);

    public async Task AssignAsync(long tripId, long driverId, long rowVersion, string basis, CancellationToken token = default)
    {
        var result = await SendAsync<JsonElement>(HttpMethod.Post, $"api/trips/{tripId}/assignments",
            new { DriverId = driverId, RowVersion = rowVersion, PlanningBasis = basis }, token, true);
        if (result.ValueKind != JsonValueKind.Object || !result.TryGetProperty("assignmentId", out var assignment)
            || assignment.ValueKind != JsonValueKind.Number || !assignment.TryGetInt64(out var assignmentId) || assignmentId <= 0
            || !result.TryGetProperty("tripId", out var trip) || trip.ValueKind != JsonValueKind.Number || !trip.TryGetInt64(out var assignedTrip) || assignedTrip != tripId
            || !result.TryGetProperty("driverId", out var driver) || driver.ValueKind != JsonValueKind.Number || !driver.TryGetInt64(out var assignedDriver) || assignedDriver != driverId
            || !result.TryGetProperty("status", out var status) || status.ValueKind != JsonValueKind.String || status.GetString() != "ASSIGNED")
            throw new AuthenticationApiException("Chưa đọc được xác nhận phân công hợp lệ. Hãy tải lại trạng thái và lịch sử.") { OutcomeUnknown = true };
    }

    private async Task<T> SendAsync<T>(HttpMethod method, string path, object? body, CancellationToken token, bool writing = false)
    {
        var accessToken = session.AccessToken
            ?? throw new AuthenticationApiException("Phiên đăng nhập đã hết hạn. Vui lòng đăng nhập lại.");
        using var request = new HttpRequestMessage(method, path);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
        if (body is not null) request.Content = JsonContent.Create(body, options: JsonOptions);
        try
        {
            using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token);
            if (!response.IsSuccessStatusCode)
            {
                var message = $"Thao tác chuyến thất bại (HTTP {(int)response.StatusCode}).";
                if ((int)response.StatusCode < 500) try
                {
                    using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync(token));
                    if (json.RootElement.TryGetProperty("detail", out var detail)
                        && detail.ValueKind == JsonValueKind.String)
                        message = TripErrorMessage.Safe(detail.GetString(), message);
                }
                catch (JsonException) { }
                if ((int)response.StatusCode >= 500) message = "Máy chủ chưa hoàn tất phản hồi. Vui lòng tải lại để kiểm tra kết quả.";
                throw new AuthenticationApiException(message, response.StatusCode) { OutcomeUnknown = writing && (int)response.StatusCode >= 500 };
            }
            return await response.Content.ReadFromJsonAsync<T>(JsonOptions, token)
                ?? throw new AuthenticationApiException("API trả về dữ liệu chuyến không hợp lệ.") { OutcomeUnknown = writing };
        }
        catch (OperationCanceledException) when (writing || !token.IsCancellationRequested)
        { throw new AuthenticationApiException(writing ? "Chưa xác định kết quả thao tác. Hãy tải lại chuyến và phân công trước khi thử tiếp." : "Máy chủ phản hồi quá lâu. Vui lòng tải lại.", isTimeout: true) { OutcomeUnknown = writing }; }
        catch (HttpRequestException)
        { throw new AuthenticationApiException(writing ? "Mất kết nối khi ghi. Chưa xác định kết quả; hãy tải lại để kiểm tra." : "Không thể kết nối tới API Logistics.") { OutcomeUnknown = writing }; }
        catch (JsonException)
        { throw new AuthenticationApiException("Không đọc được phản hồi chuyến. Hãy tải lại để xác minh kết quả.") { OutcomeUnknown = writing }; }
        catch (System.IO.IOException)
        { throw new AuthenticationApiException("Kết nối bị gián đoạn khi đọc phản hồi. Hãy tải lại để kiểm tra kết quả.") { OutcomeUnknown = writing }; }
    }
}

internal static class TripErrorMessage
{
    internal static string Safe(string? text, string fallback = "Không hoàn tất thao tác. Vui lòng tải lại hoặc đăng nhập lại.")
        => string.IsNullOrWhiteSpace(text) || new[] { "Exception", "SQLSTATE", "stack trace", "SELECT ", "INSERT ", "Npgsql" }
            .Any(term => text.Contains(term, StringComparison.OrdinalIgnoreCase)) ? fallback : text;
    internal static string From(Exception error) => error is AuthenticationApiException ? Safe(error.Message)
        : "Không hoàn tất thao tác. Vui lòng tải lại để kiểm tra kết quả.";
}
