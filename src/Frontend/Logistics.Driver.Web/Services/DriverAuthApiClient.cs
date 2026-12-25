using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Logistics.Contracts.Authentication;
using Logistics.Contracts.Drivers;
using Logistics.Contracts.Notifications;
using Logistics.Contracts.Payroll;
using Logistics.Contracts.Schedules;
using System.Globalization;

namespace Logistics.Driver.Web.Services;

public sealed class DriverAuthApiClient(HttpClient http)
{
    public async Task<LoginResponse> LoginAsync(string username, string password, CancellationToken cancellationToken) =>
        await SendAsync<LoginResponse>("api/auth/driver/login", new LoginRequest
        {
            Username = username, Password = password, DeviceName = "Logistics Driver Web"
        }, null, cancellationToken);

    public Task<LoginResponse> ChangeTemporaryPasswordAsync(string token, ChangePasswordRequest request,
        CancellationToken cancellationToken) =>
        SendAsync<LoginResponse>("api/auth/change-temporary-password", request, token, cancellationToken);

    public async Task ChangePasswordNoContentAsync(
        string accessToken,
        ChangePasswordRequest request,
        CancellationToken cancellationToken)
    {
        using var message = new HttpRequestMessage(HttpMethod.Post, "api/auth/change-password")
        {
            Content = JsonContent.Create(request)
        };
        message.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);

        await WithResponseAsync(message, async response =>
        {
            if (response.StatusCode == HttpStatusCode.NoContent)
            {
                return true;
            }

            if (response.IsSuccessStatusCode)
            {
                throw new HttpRequestException("Máy chủ trả về phản hồi không mong đợi khi đổi mật khẩu.");
            }

            string? detail = null;
            try
            {
                using var json = await JsonDocument.ParseAsync(
                    await response.Content.ReadAsStreamAsync(cancellationToken),
                    cancellationToken: cancellationToken);
                if (json.RootElement.ValueKind == JsonValueKind.Object &&
                    json.RootElement.TryGetProperty("detail", out var value) &&
                    value.ValueKind == JsonValueKind.String)
                {
                    detail = value.GetString();
                }
            }
            catch (JsonException)
            {
                // Keep generic error detail when response body is not JSON.
            }

            throw new DriverApiException(response.StatusCode, detail);
        }, cancellationToken);
    }

    public async Task<LoginResponse> RefreshAsync(string refreshToken, CancellationToken cancellationToken) =>
        await SendAsync<LoginResponse>("api/auth/refresh", new RefreshTokenRequest
        {
            RefreshToken = refreshToken, DeviceName = "Logistics Driver Web"
        }, null, cancellationToken);

    public async Task<bool> IsActiveDriverAsync(string accessToken, CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, "api/auth/me");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
        return await WithResponseAsync(request, async response =>
        {
            if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden) return false;
            if (!response.IsSuccessStatusCode) throw new HttpRequestException("Không thể xác minh phiên với máy chủ.");
            var user = await response.Content.ReadFromJsonAsync<CurrentUserResponse>(cancellationToken);
            return user is { Role: "Driver", MustChangePassword: false };
        }, cancellationToken);
    }

    public async Task LogoutAsync(string accessToken, string refreshToken, CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, "api/auth/logout")
        {
            Content = JsonContent.Create(new RefreshTokenRequest { RefreshToken = refreshToken })
        };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
        await WithResponseAsync(request, response =>
        {
            if (!response.IsSuccessStatusCode) throw new HttpRequestException("Máy chủ chưa xác nhận đăng xuất.");
            return Task.FromResult(true);
        }, cancellationToken);
    }

    public Task<MyDriverProfileResponse> GetMyProfileAsync(string accessToken, CancellationToken cancellationToken) =>
        SendAsync<MyDriverProfileResponse>(HttpMethod.Get, "api/driver/me/profile", null, accessToken, cancellationToken);

    public Task<List<DriverRealtimeTrip>> GetMyRealtimeTripsAsync(string accessToken, CancellationToken cancellationToken) =>
        SendAsync<List<DriverRealtimeTrip>>(HttpMethod.Get, "api/realtime/trips", null, accessToken, cancellationToken);

    public Task<WorkScheduleWeekResponse> GetMyScheduleWeekAsync(string accessToken, DateOnly? date,
        CancellationToken cancellationToken)
    {
        var path = "api/driver/me/work-schedules/week";
        if (date is not null)
            path += "?date=" + date.Value.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        return SendAsync<WorkScheduleWeekResponse>(HttpMethod.Get, path, null, accessToken, cancellationToken);
    }

    public Task<MyDriverPayrollResponse> GetMyPayrollAsync(
        string accessToken,
        string? month,
        CancellationToken cancellationToken)
    {
        var path = "api/driver/me/payroll";
        if (!string.IsNullOrWhiteSpace(month))
        {
            path += "?month=" + Uri.EscapeDataString(month.Trim());
        }

        return SendAsync<MyDriverPayrollResponse>(HttpMethod.Get, path, null, accessToken, cancellationToken);
    }

    public Task<NotificationInboxResponse> GetMyNotificationsAsync(
        string accessToken,
        NotificationInboxQuery query,
        CancellationToken cancellationToken)
    {
        var type = Uri.EscapeDataString(query.Type ?? NotificationInboxTypes.All);
        var search = Uri.EscapeDataString(query.Search ?? string.Empty);
        var unreadOnly = query.UnreadOnly ? "true" : "false";
        var path = $"api/notifications/inbox?type={type}&unreadOnly={unreadOnly}&search={search}&page={query.Page}&pageSize={query.PageSize}";
        return SendAsync<NotificationInboxResponse>(HttpMethod.Get, path, null, accessToken, cancellationToken);
    }

    public Task<NotificationUnreadCountResponse> GetMyNotificationUnreadCountAsync(
        string accessToken,
        CancellationToken cancellationToken) =>
        SendAsync<NotificationUnreadCountResponse>(HttpMethod.Get, "api/notifications/inbox/unread-count", null, accessToken, cancellationToken);

    public Task<NotificationMarkReadResponse> MarkMyNotificationReadAsync(
        string accessToken,
        long notificationId,
        CancellationToken cancellationToken) =>
        SendAsync<NotificationMarkReadResponse>(HttpMethod.Post, $"api/notifications/inbox/{notificationId}/read", null, accessToken, cancellationToken);

    public Task<NotificationMarkAllReadResponse> MarkAllMyNotificationsReadAsync(
        string accessToken,
        CancellationToken cancellationToken) =>
        SendAsync<NotificationMarkAllReadResponse>(HttpMethod.Post, "api/notifications/inbox/read-all", null, accessToken, cancellationToken);


    private async Task<T> SendAsync<T>(string path, object body, string? token, CancellationToken cancellationToken)
        => await SendAsync<T>(HttpMethod.Post, path, body, token, cancellationToken);

    private async Task<T> SendAsync<T>(HttpMethod method, string path, object? body, string? token,
        CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(method, path);
        if (body is not null) request.Content = JsonContent.Create(body);
        if (token is not null) request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return await WithResponseAsync(request, async response =>
        {
            if (response.IsSuccessStatusCode)
                return (await response.Content.ReadFromJsonAsync<T>(cancellationToken))
                    ?? throw new HttpRequestException("Máy chủ trả về dữ liệu không hợp lệ.");

            string? detail = null;
            try
            {
                using var json = await JsonDocument.ParseAsync(await response.Content.ReadAsStreamAsync(cancellationToken),
                    cancellationToken: cancellationToken);
                if (json.RootElement.ValueKind == JsonValueKind.Object &&
                    json.RootElement.TryGetProperty("detail", out var value) && value.ValueKind == JsonValueKind.String)
                    detail = value.GetString();
            }
            catch (JsonException) { }
            throw new DriverApiException(response.StatusCode, detail);
        }, cancellationToken);
    }

    private async Task<T> WithResponseAsync<T>(HttpRequestMessage request,
        Func<HttpResponseMessage, Task<T>> readResponse, CancellationToken cancellationToken)
    {
        try
        {
            using var response = await http.SendAsync(request, cancellationToken);
            return await readResponse(response);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            // HttpClient timeout is a transport failure; caller cancellation must propagate unchanged.
            throw new HttpRequestException("Máy chủ không phản hồi trong thời gian cho phép. Vui lòng thử lại.");
        }
    }
}

public sealed record DriverRealtimeTrip(long Id, string TripCode, string Status);

public sealed class DriverApiException : Exception
{
    public DriverApiException(HttpStatusCode statusCode, string? detail) : base(detail)
    {
        StatusCode = statusCode;
        Detail = string.IsNullOrWhiteSpace(detail) ? null : detail;
    }

    public HttpStatusCode StatusCode { get; }
    private string? Detail { get; }
    public string SafeMessage => StatusCode switch
    {
        HttpStatusCode.Unauthorized => Detail ?? "Tên đăng nhập hoặc mật khẩu không đúng.",
        HttpStatusCode.Forbidden => Detail ?? "Tài khoản đang bị khóa hoặc mật khẩu tạm đã hết hạn.",
        HttpStatusCode.BadRequest => Detail ?? "Thông tin gửi đi không hợp lệ.",
        HttpStatusCode.UnprocessableEntity => Detail ?? "Không đủ điều kiện để cập nhật trạng thái.",
        HttpStatusCode.Conflict => Detail ?? "Trạng thái đã thay đổi. Hãy tải lại.",
        _ => "Dịch vụ hiện không xử lý được yêu cầu. Vui lòng thử lại."
    };
}
