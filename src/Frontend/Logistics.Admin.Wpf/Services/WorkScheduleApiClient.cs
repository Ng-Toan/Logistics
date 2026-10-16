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
    public async Task<WorkScheduleWeekResponse> GetWeekAsync(
        DateOnly date,
        CancellationToken cancellationToken = default)
    {
        var token = session.AccessToken
            ?? throw new AuthenticationApiException("Phiên đăng nhập không còn hợp lệ. Vui lòng đăng nhập lại.");
        using var request = new HttpRequestMessage(
            HttpMethod.Get,
            $"api/work-schedules/week?date={date:yyyy-MM-dd}");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);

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
                var message = $"Không tải được lịch làm việc (HTTP {(int)response.StatusCode}).";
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

            return await response.Content.ReadFromJsonAsync<WorkScheduleWeekResponse>(
                cancellationToken: cancellationToken)
                ?? throw new AuthenticationApiException("API trả về dữ liệu lịch không hợp lệ.");
        }
    }
}
