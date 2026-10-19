using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Logistics.Contracts.Schedules;

namespace Logistics.Admin.Wpf.Services;

internal sealed class WorkScheduleApiClient(
    HttpClient httpClient,
    IAuthenticationSession session) : IWorkScheduleApiClient
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    public Task<WorkScheduleWeekResponse> GetWeekAsync(DateOnly date, CancellationToken cancellationToken = default) =>
        SendAsync(HttpMethod.Get, $"api/work-schedules/week?date={date:yyyy-MM-dd}", null, cancellationToken);

    public Task<WorkScheduleWeekResponse> CreateAsync(CreateWorkScheduleRequest request, CancellationToken cancellationToken = default) =>
        SendAsync(HttpMethod.Post, "api/work-schedules", request, cancellationToken);

    public Task<WorkScheduleWeekResponse> AddEntryAsync(long scheduleId, AddWorkScheduleEntryRequest request, CancellationToken cancellationToken = default) =>
        SendAsync(HttpMethod.Post, $"api/work-schedules/{scheduleId}/entries", request, cancellationToken);

    public Task<WorkScheduleWeekResponse> UpdateEntryAsync(long scheduleId, long entryId, UpdateWorkScheduleEntryRequest request, CancellationToken cancellationToken = default) =>
        SendAsync(HttpMethod.Put, $"api/work-schedules/{scheduleId}/entries/{entryId}", request, cancellationToken);

    public Task<WorkScheduleWeekResponse> DeleteEntryAsync(long scheduleId, long entryId, DeleteWorkScheduleEntryRequest request, CancellationToken cancellationToken = default) =>
        SendAsync(HttpMethod.Delete, $"api/work-schedules/{scheduleId}/entries/{entryId}", request, cancellationToken);

    public Task<WorkScheduleWeekResponse> PublishAsync(long scheduleId, long rowVersion, CancellationToken cancellationToken = default) =>
        SendAsync(HttpMethod.Post, $"api/work-schedules/{scheduleId}/publish", new PublishWorkScheduleRequest(rowVersion), cancellationToken);

    public Task<CreateScheduleDayOffResponse> CreateDayOffAsync(CreateScheduleDayOffRequest request, CancellationToken cancellationToken = default) =>
        SendAsync<CreateScheduleDayOffResponse>(HttpMethod.Post, "api/work-schedules/day-offs", request, cancellationToken);

    private Task<WorkScheduleWeekResponse> SendAsync(
        HttpMethod method, string path, object? body, CancellationToken cancellationToken) =>
        SendAsync<WorkScheduleWeekResponse>(method, path, body, cancellationToken);

    private async Task<T> SendAsync<T>(
        HttpMethod method, string path, object? body, CancellationToken cancellationToken)
    {
        var token = session.AccessToken
            ?? throw new AuthenticationApiException("Phiên đăng nhập không còn hợp lệ. Vui lòng đăng nhập lại.");
        using var request = new HttpRequestMessage(method, path);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        if (body is not null) request.Content = JsonContent.Create(body, options: JsonOptions);

        HttpResponseMessage response;
        try
        {
            response = await httpClient.SendAsync(request, cancellationToken);
        }
        catch (TaskCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new AuthenticationApiException("Máy chủ phản hồi quá lâu. Vui lòng thử lại.");
        }
        catch (HttpRequestException)
        {
            throw new AuthenticationApiException("Không thể kết nối tới API Logistics.");
        }

        using (response)
        {
            if (!response.IsSuccessStatusCode)
            {
                var message = $"Không thực hiện được thao tác lịch (HTTP {(int)response.StatusCode}).";
                try
                {
                    using var document = JsonDocument.Parse(
                        await response.Content.ReadAsStringAsync(cancellationToken));
                    if (document.RootElement.TryGetProperty("detail", out var detail)
                        && detail.ValueKind == JsonValueKind.String)
                        message = detail.GetString() ?? message;
                }
                catch (JsonException)
                {
                    // Giữ thông báo HTTP khi API không trả ProblemDetails.
                }
                throw new AuthenticationApiException(message, response.StatusCode);
            }

            return await response.Content.ReadFromJsonAsync<T>(
                JsonOptions, cancellationToken)
                ?? throw new AuthenticationApiException("API trả về dữ liệu lịch không hợp lệ.");
        }
    }
}
