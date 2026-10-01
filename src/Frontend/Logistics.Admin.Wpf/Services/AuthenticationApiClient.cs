using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Logistics.Contracts.Authentication;

namespace Logistics.Admin.Wpf.Services;

internal sealed class AuthenticationApiClient(HttpClient httpClient, IAuthenticationSession session)
    : IAuthenticationApiClient
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    public Task<LoginResponse> LoginAdminAsync(LoginRequest request, CancellationToken cancellationToken = default) =>
        SendAsync<LoginResponse>(HttpMethod.Post, "api/auth/admin/login", request, null, cancellationToken);

    public Task<LoginResponse> RefreshAsync(string refreshToken, string? deviceName = null, CancellationToken cancellationToken = default) =>
        SendAsync<LoginResponse>(HttpMethod.Post, "api/auth/refresh", new RefreshTokenRequest
        {
            RefreshToken = refreshToken,
            DeviceName = deviceName
        }, null, cancellationToken);

    public Task<LoginResponse> ChangeTemporaryPasswordAsync(ChangePasswordRequest request, CancellationToken cancellationToken = default) =>
        SendAsync<LoginResponse>(HttpMethod.Post, "api/auth/change-temporary-password", request, RequireAccessToken(), cancellationToken);

    public Task ChangePasswordAsync(ChangePasswordRequest request, CancellationToken cancellationToken = default) =>
        SendAsync(HttpMethod.Post, "api/auth/change-password", request, RequireAccessToken(), cancellationToken);

    public Task LogoutAsync(string refreshToken, CancellationToken cancellationToken = default) =>
        SendAsync(HttpMethod.Post, "api/auth/logout", new RefreshTokenRequest { RefreshToken = refreshToken }, RequireAccessToken(), cancellationToken);

    public Task<CurrentUserResponse> GetCurrentUserAsync(CancellationToken cancellationToken = default) =>
        SendAsync<CurrentUserResponse>(HttpMethod.Get, "api/auth/me", null, RequireAccessToken(), cancellationToken);

    private string RequireAccessToken() =>
        session.AccessToken ?? throw new AuthenticationApiException("Phiên đăng nhập không còn hợp lệ. Vui lòng đăng nhập lại.");

    private async Task SendAsync(HttpMethod method, string path, object? body, string? bearerToken, CancellationToken cancellationToken)
    {
        using var response = await SendCoreAsync(method, path, body, bearerToken, cancellationToken);
        if (!response.IsSuccessStatusCode) throw await CreateExceptionAsync(response, cancellationToken);
    }

    private async Task<T> SendAsync<T>(HttpMethod method, string path, object? body, string? bearerToken, CancellationToken cancellationToken)
    {
        using var response = await SendCoreAsync(method, path, body, bearerToken, cancellationToken);
        if (!response.IsSuccessStatusCode) throw await CreateExceptionAsync(response, cancellationToken);

        return await response.Content.ReadFromJsonAsync<T>(JsonOptions, cancellationToken)
            ?? throw new AuthenticationApiException("Máy chủ trả về dữ liệu không hợp lệ.", response.StatusCode);
    }

    private async Task<HttpResponseMessage> SendCoreAsync(HttpMethod method, string path, object? body, string? bearerToken, CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(method, path);
        if (body is not null) request.Content = JsonContent.Create(body, options: JsonOptions);
        if (!string.IsNullOrWhiteSpace(bearerToken))
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", bearerToken);

        try
        {
            return await httpClient.SendAsync(request, cancellationToken);
        }
        catch (TaskCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new AuthenticationApiException("Máy chủ phản hồi quá lâu. Vui lòng thử lại.");
        }
        catch (HttpRequestException)
        {
            throw new AuthenticationApiException("Không thể kết nối tới máy chủ Logistics. Hãy kiểm tra API đang chạy.");
        }
    }

    private static async Task<AuthenticationApiException> CreateExceptionAsync(HttpResponseMessage response, CancellationToken cancellationToken)
    {
        var message = response.StatusCode switch
        {
            System.Net.HttpStatusCode.BadRequest => "Dữ liệu gửi lên không hợp lệ.",
            System.Net.HttpStatusCode.Unauthorized => "Tên đăng nhập, mật khẩu hoặc phiên đăng nhập không hợp lệ.",
            System.Net.HttpStatusCode.Forbidden => "Tài khoản không được phép thực hiện thao tác này.",
            System.Net.HttpStatusCode.NotFound => "Không tìm thấy chức năng yêu cầu.",
            _ => "Máy chủ gặp lỗi. Vui lòng thử lại sau."
        };

        try
        {
            var content = await response.Content.ReadAsStringAsync(cancellationToken);
            using var document = JsonDocument.Parse(content);
            if (document.RootElement.TryGetProperty("detail", out var detail) && !string.IsNullOrWhiteSpace(detail.GetString()))
            {
                message = detail.GetString()!;
            }
            else if (document.RootElement.TryGetProperty("errors", out var errors) && errors.ValueKind == JsonValueKind.Object)
            {
                foreach (var property in errors.EnumerateObject())
                {
                    if (property.Value.ValueKind == JsonValueKind.Array && property.Value.GetArrayLength() > 0)
                    {
                        message = property.Value[0].GetString() ?? message;
                        break;
                    }
                }
            }
        }
        catch (JsonException)
        {
            // Keep the status-based message when the body is not ProblemDetails JSON.
        }

        return new AuthenticationApiException(message, response.StatusCode);
    }
}
