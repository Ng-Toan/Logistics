using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Logistics.Contracts.Notifications;

namespace Logistics.Admin.Wpf.Services;

public interface INotificationApiClient
{
    Task<NotificationFeedResponse> ReadAsync(NotificationFeedQuery query, CancellationToken ct = default);
}

public sealed class NotificationApiClient(HttpClient http, IAuthenticationSession session) : INotificationApiClient
{
    public async Task<NotificationFeedResponse> ReadAsync(NotificationFeedQuery query, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(session.AccessToken))
            throw new AuthenticationApiException("Vui lòng đăng nhập lại để xem Thông báo.", HttpStatusCode.Unauthorized);
        var url = $"api/notifications?kind={Uri.EscapeDataString(query.Kind ?? NotificationKinds.All)}&search={Uri.EscapeDataString(query.Search ?? "")}&page={query.Page}&pageSize={query.PageSize}";
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", session.AccessToken);
        try
        {
            using var response = await http.SendAsync(request, ct);
            if (!response.IsSuccessStatusCode) throw new AuthenticationApiException(response.StatusCode switch
            {
                HttpStatusCode.Unauthorized => "Phiên đăng nhập đã hết hạn. Vui lòng đăng nhập lại.",
                HttpStatusCode.Forbidden => "Tài khoản không có quyền xem Thông báo quản trị.",
                HttpStatusCode.BadRequest => "Bộ lọc thông báo không hợp lệ. Vui lòng kiểm tra và thử lại.",
                _ => "Không tải được Thông báo. Vui lòng thử làm mới."
            }, response.StatusCode);
            var result = await response.Content.ReadFromJsonAsync<NotificationFeedResponse>(ct);
            if (result == null || result.Items == null || result.Kind == null || result.Search == null ||
                result.Page < 1 || result.PageSize < 1 || result.Total < 0 ||
                result.Items.Any(i => i == null || i.TripId < 1))
                throw new AuthenticationApiException("Dữ liệu Thông báo trả về không hợp lệ.");
            return result;
        }
        catch (HttpRequestException) { throw new AuthenticationApiException("Không thể kết nối API để tải Thông báo."); }
        catch (JsonException) { throw new AuthenticationApiException("Dữ liệu Thông báo trả về không hợp lệ."); }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        { throw new AuthenticationApiException("API phản hồi quá chậm. Vui lòng thử làm mới.", isTimeout: true); }
    }
}
