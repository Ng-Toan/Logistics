using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Logistics.Contracts.Notifications;

namespace Logistics.Admin.Wpf.Services;

public interface INotificationInboxApiClient
{
    Task<NotificationInboxResponse> ReadInboxAsync(NotificationInboxQuery query, CancellationToken ct = default);
    Task<NotificationUnreadCountResponse> GetUnreadCountAsync(CancellationToken ct = default);
    Task<NotificationMarkReadResponse> MarkReadAsync(long notificationId, CancellationToken ct = default);
    Task<NotificationMarkAllReadResponse> MarkAllReadAsync(CancellationToken ct = default);
}

public sealed class NotificationInboxApiClient(HttpClient http, IAuthenticationSession session) : INotificationInboxApiClient
{
    public async Task<NotificationInboxResponse> ReadInboxAsync(
        NotificationInboxQuery query,
        CancellationToken ct = default)
    {
        var type = Uri.EscapeDataString(query.Type ?? NotificationInboxTypes.All);
        var search = Uri.EscapeDataString(query.Search ?? string.Empty);
        var unreadOnly = query.UnreadOnly ? "true" : "false";
        var url = $"api/notifications/inbox?type={type}&unreadOnly={unreadOnly}&search={search}&page={query.Page}&pageSize={query.PageSize}";

        using var request = CreateAuthorizedRequest(HttpMethod.Get, url, noReplay: false);
        var result = await SendAsync<NotificationInboxResponse>(request, ct);
        if (result.Items is null || result.Page < 1 || result.PageSize < 1 || result.Total < 0 || result.UnreadCount < 0)
        {
            throw new AuthenticationApiException("Dữ liệu hộp thư thông báo trả về không hợp lệ.");
        }

        return result;
    }

    public async Task<NotificationUnreadCountResponse> GetUnreadCountAsync(CancellationToken ct = default)
    {
        using var request = CreateAuthorizedRequest(HttpMethod.Get, "api/notifications/inbox/unread-count", noReplay: false);
        var result = await SendAsync<NotificationUnreadCountResponse>(request, ct);
        if (result.UnreadCount < 0)
        {
            throw new AuthenticationApiException("Số lượng thông báo chưa đọc không hợp lệ.");
        }

        return result;
    }

    public async Task<NotificationMarkReadResponse> MarkReadAsync(long notificationId, CancellationToken ct = default)
    {
        using var request = CreateAuthorizedRequest(HttpMethod.Post, $"api/notifications/inbox/{notificationId}/read", noReplay: true);
        return await SendAsync<NotificationMarkReadResponse>(request, ct);
    }

    public async Task<NotificationMarkAllReadResponse> MarkAllReadAsync(CancellationToken ct = default)
    {
        using var request = CreateAuthorizedRequest(HttpMethod.Post, "api/notifications/inbox/read-all", noReplay: true);
        return await SendAsync<NotificationMarkAllReadResponse>(request, ct);
    }

    private HttpRequestMessage CreateAuthorizedRequest(HttpMethod method, string relativeUrl, bool noReplay)
    {
        if (string.IsNullOrWhiteSpace(session.AccessToken))
        {
            throw new AuthenticationApiException("Vui lòng đăng nhập lại để xem hộp thư thông báo.", HttpStatusCode.Unauthorized);
        }

        var request = new HttpRequestMessage(method, relativeUrl);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", session.AccessToken);
        if (noReplay)
        {
            request.Options.Set(AuthenticatedHttpHandler.NoReplay, true);
        }

        return request;
    }

    private async Task<T> SendAsync<T>(HttpRequestMessage request, CancellationToken ct)
    {
        try
        {
            using var response = await http.SendAsync(request, ct);
            if (!response.IsSuccessStatusCode)
            {
                throw new AuthenticationApiException(response.StatusCode switch
                {
                    HttpStatusCode.Unauthorized => "Phiên đăng nhập đã hết hạn. Vui lòng đăng nhập lại.",
                    HttpStatusCode.Forbidden => "Tài khoản không có quyền truy cập hộp thư thông báo này.",
                    HttpStatusCode.NotFound => "Không tìm thấy thông báo hoặc đã thuộc tài khoản khác.",
                    HttpStatusCode.BadRequest => "Yêu cầu hộp thư thông báo không hợp lệ.",
                    _ => "Không thể xử lý hộp thư thông báo. Vui lòng thử lại."
                }, response.StatusCode);
            }

            return await response.Content.ReadFromJsonAsync<T>(ct)
                ?? throw new AuthenticationApiException("Dữ liệu hộp thư thông báo trả về không hợp lệ.");
        }
        catch (HttpRequestException)
        {
            throw new AuthenticationApiException("Không thể kết nối máy chủ để xử lý thông báo.");
        }
        catch (JsonException)
        {
            throw new AuthenticationApiException("Dữ liệu hộp thư thông báo trả về không hợp lệ.");
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new AuthenticationApiException("Máy chủ phản hồi quá chậm. Vui lòng thử lại.", isTimeout: true);
        }
    }
}
