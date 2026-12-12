using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Logistics.Contracts.Dashboard;

namespace Logistics.Admin.Wpf.Services;

public interface IDashboardApiClient
{
    Task<DashboardOperationsResponse> ReadAsync(CancellationToken cancellationToken = default);
}

public sealed class DashboardApiClient(HttpClient http, IAuthenticationSession session) : IDashboardApiClient
{
    public async Task<DashboardOperationsResponse> ReadAsync(CancellationToken cancellationToken = default)
    {
        var token = session.AccessToken;
        if (string.IsNullOrWhiteSpace(token))
            throw new AuthenticationApiException("Vui lòng đăng nhập lại để tải Tổng quan.", HttpStatusCode.Unauthorized);
        using var request = new HttpRequestMessage(HttpMethod.Get, "api/dashboard/operations");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        try
        {
            using var response = await http.SendAsync(request, cancellationToken);
            if (!response.IsSuccessStatusCode)
                throw new AuthenticationApiException(response.StatusCode switch
                {
                    HttpStatusCode.Unauthorized => "Phiên đăng nhập đã hết hạn. Vui lòng đăng nhập lại.",
                    HttpStatusCode.Forbidden => "Tài khoản không có quyền xem Tổng quan quản trị.",
                    _ => "Không tải được Tổng quan. Vui lòng thử làm mới."
                }, response.StatusCode);
            return await response.Content.ReadFromJsonAsync<DashboardOperationsResponse>(cancellationToken)
                ?? throw new AuthenticationApiException("Dữ liệu Tổng quan trả về không hợp lệ.");
        }
        catch (HttpRequestException)
        { throw new AuthenticationApiException("Không thể kết nối API để tải Tổng quan."); }
        catch (JsonException)
        { throw new AuthenticationApiException("Dữ liệu Tổng quan trả về không hợp lệ."); }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        { throw new AuthenticationApiException("API phản hồi quá chậm. Vui lòng thử làm mới.", isTimeout: true); }
    }
}
