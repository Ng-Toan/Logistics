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

    public Task<LoginResponse> LoginWorkspaceAsync(LoginRequest request, CancellationToken cancellationToken = default) =>
        SendAsync<LoginResponse>(HttpMethod.Post, "api/auth/workspace/login", request, null, cancellationToken);

    public Task<LoginResponse> LoginStaffAsync(LoginRequest request, CancellationToken cancellationToken = default) =>
        SendAsync<LoginResponse>(HttpMethod.Post, "api/auth/staff/login", request, null, cancellationToken);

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
        // Logout must revoke the current rotated refresh token, not the token captured before refresh.
        if (path == "api/auth/logout" && body is RefreshTokenRequest logout)
            request.Options.Set(AuthenticatedHttpHandler.RefreshContent,
                () => JsonContent.Create(new RefreshTokenRequest { RefreshToken = session.RefreshToken ?? logout.RefreshToken }, options: JsonOptions));
        if (!string.IsNullOrWhiteSpace(bearerToken))
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", bearerToken);

        try
        {
            return await httpClient.SendAsync(request, cancellationToken);
        }
        catch (TaskCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new AuthenticationApiException("Máy chủ phản hồi quá lâu. Vui lòng thử lại.", isTimeout: true);
        }
        catch (HttpRequestException)
        {
            throw new AuthenticationApiException("Không thể kết nối tới máy chủ Logistics. Hãy kiểm tra API đang chạy.");
        }
        catch (AuthenticationRefreshException error)
        {
            throw new AuthenticationApiException(error.Failure == AuthenticationRefreshFailure.Timeout
                ? "Gia hạn phiên phản hồi quá lâu. Vui lòng thử lại."
                : "Không thể gia hạn phiên lúc này. Kiểm tra kết nối API và thử lại.", isTimeout: error.Failure == AuthenticationRefreshFailure.Timeout);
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

        var problem = await ApiProblemDetails.ReadAsync(response, cancellationToken);
        message = problem.Detail ?? problem.FirstValidationError ?? message;

        return new AuthenticationApiException(message, response.StatusCode);
    }
}
