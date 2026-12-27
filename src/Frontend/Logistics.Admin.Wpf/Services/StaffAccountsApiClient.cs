using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using Logistics.Contracts.Staff;

namespace Logistics.Admin.Wpf.Services;

public sealed class StaffAccountsApiClient(HttpClient http, IAuthenticationSession session)
{
    public Task<StaffAccountResponse[]> ListAsync() => ReadAsync<StaffAccountResponse[]>(HttpMethod.Get, "");
    public Task<StaffAccountResponse> CreateAsync(CreateStaffRequest input) =>
        ReadAsync<StaffAccountResponse>(HttpMethod.Post, "", input);
    public Task<StaffAccountResponse> UpdateAsync(long id, UpdateStaffProfileRequest input) =>
        ReadAsync<StaffAccountResponse>(HttpMethod.Put, $"/{id}", input);
    public Task<StaffAccountUnlockResponse> ResetAsync(long id, ResetStaffPasswordRequest input) =>
        ReadAsync<StaffAccountUnlockResponse>(HttpMethod.Post, $"/{id}/reset-password", input);
    public Task<StaffAccountResponse> LockAsync(long id, string reason) =>
        ReadAsync<StaffAccountResponse>(HttpMethod.Post, $"/{id}/lock", new StaffAccountChangeRequest(reason));
    public Task<StaffAccountUnlockResponse> UnlockAsync(long id, string reason) =>
        ReadAsync<StaffAccountUnlockResponse>(HttpMethod.Post, $"/{id}/unlock", new StaffAccountChangeRequest(reason));

    private async Task<T> ReadAsync<T>(HttpMethod method, string path, object? input = null)
    {
        if (!session.IsAuthenticated || !string.Equals(session.Role, "Admin", StringComparison.OrdinalIgnoreCase))
        {
            throw new AuthenticationApiException("Chỉ quản trị viên được quản lý nhân viên.");
        }

        using var request = new HttpRequestMessage(method, "api/staff-accounts" + path);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", session.AccessToken);
        if (input is not null)
        {
            request.Content = JsonContent.Create(input);
        }

        return await ApiWriteTransport.SendJsonAsync<T>(
            http,
            request,
            jsonOptions: null,
            readFallback: "Không tải được danh sách tài khoản nhân viên. Vui lòng thử lại.",
            writeFallback: "Không thực hiện được thao tác tài khoản.",
            uncertainMessage: "Chưa xác định được kết quả thao tác tài khoản. Hãy bấm Làm mới để đối chiếu trước khi thực hiện tiếp.");
    }
}
