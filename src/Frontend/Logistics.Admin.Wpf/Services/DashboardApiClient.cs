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

    Task<DashboardOperationsResponse> ReadAsync(int trendDays, CancellationToken cancellationToken = default) =>
        ReadAsync(cancellationToken);
}

public sealed class DashboardApiClient(HttpClient http, IAuthenticationSession session) : IDashboardApiClient
{
    public Task<DashboardOperationsResponse> ReadAsync(CancellationToken cancellationToken = default) =>
        ReadAsync(7, cancellationToken);

    public async Task<DashboardOperationsResponse> ReadAsync(int trendDays, CancellationToken cancellationToken = default)
    {
        var token = session.AccessToken;
        if (string.IsNullOrWhiteSpace(token))
        {
            throw new AuthenticationApiException("Vui lòng đăng nhập lại để tải Tổng quan.", HttpStatusCode.Unauthorized);
        }

        var path = trendDays == 7
            ? "api/dashboard/operations"
            : $"api/dashboard/operations?days={trendDays}";

        using var request = new HttpRequestMessage(HttpMethod.Get, path);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        try
        {
            using var response = await http.SendAsync(request, cancellationToken);
            if (!response.IsSuccessStatusCode)
            {
                throw new AuthenticationApiException(response.StatusCode switch
                {
                    HttpStatusCode.Unauthorized => "Phiên đăng nhập đã hết hạn. Vui lòng đăng nhập lại.",
                    HttpStatusCode.Forbidden => "Tài khoản không có quyền xem Tổng quan quản trị.",
                    HttpStatusCode.BadRequest => "Khoảng thời gian xu hướng không hợp lệ.",
                    _ => "Không tải được Tổng quan. Vui lòng thử làm mới."
                }, response.StatusCode);
            }

            return await response.Content.ReadFromJsonAsync<DashboardOperationsResponse>(cancellationToken)
                ?? throw new AuthenticationApiException("Dữ liệu Tổng quan trả về không hợp lệ.");
        }
        catch (HttpRequestException)
        {
            throw new AuthenticationApiException("Không thể kết nối máy chủ để tải Tổng quan.");
        }
        catch (JsonException)
        {
            throw new AuthenticationApiException("Dữ liệu Tổng quan trả về không hợp lệ.");
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new AuthenticationApiException("Máy chủ phản hồi quá chậm. Vui lòng thử làm mới.", isTimeout: true);
        }
    }
}
