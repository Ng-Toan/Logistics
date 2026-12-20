using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using Logistics.Contracts.Staff;

namespace Logistics.Admin.Wpf.Services;

public sealed class StaffWorkspaceApiClient(HttpClient http, IAuthenticationSession session)
{
    public Task<StaffProfileResponse> ProfileAsync(CancellationToken ct) => Send<StaffProfileResponse>("profile", null, ct);
    public Task<StaffDashboardResponse> DashboardAsync(CancellationToken ct) => Send<StaffDashboardResponse>("dashboard", null, ct);
    public Task<StaffNotificationResponse> NotificationsAsync(CancellationToken ct) => Send<StaffNotificationResponse>("notifications", null, ct);
    public Task<StaffNotificationResponse> ReadAsync(StaffNotificationReadRequest input, CancellationToken ct) => Send<StaffNotificationResponse>("notifications/read", input, ct);

    private async Task<T> Send<T>(string route, object? input, CancellationToken ct)
    {
        if (!session.IsAuthenticated || !WorkspaceAccess.IsStaff(session))
            throw new AuthenticationApiException("Cần đăng nhập tài khoản nhân viên.");
        var account = session.AccountId;
        using var request = new HttpRequestMessage(input is null ? HttpMethod.Get : HttpMethod.Post, "api/staff/workspace/" + route);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", session.AccessToken);
        if (input is not null)
        {
            request.Content = JsonContent.Create(input);
            request.Options.Set(AuthenticatedHttpHandler.NoReplay, true);
        }
        using var response = await http.SendAsync(request, ct);
        if (!response.IsSuccessStatusCode)
        {
            var problem = await ApiProblemDetails.ReadAsync(response, ct);
            throw new AuthenticationApiException(problem.FirstValidationError ?? problem.Detail ?? "Không tải được không gian nhân viên.", response.StatusCode);
        }
        var result = await response.Content.ReadFromJsonAsync<T>(ct)
            ?? throw new AuthenticationApiException("Dữ liệu trả về chưa đầy đủ.");
        if (session.AccountId != account || !session.IsAuthenticated) throw new OperationCanceledException(ct);
        return result;
    }
}
