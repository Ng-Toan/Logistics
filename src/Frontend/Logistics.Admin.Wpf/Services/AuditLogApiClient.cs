using System.Globalization;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Logistics.Contracts.AuditLogs;

namespace Logistics.Admin.Wpf.Services;

public interface IAuditLogApiClient
{
    Task<AuditLogPageResponse> GetLogsAsync(AuditLogQuery query, CancellationToken ct = default);
    Task<AuditLogDetailResponse> GetDetailAsync(long id, CancellationToken ct = default);
}

public sealed class AuditLogApiClient(HttpClient http, IAuthenticationSession session) : IAuditLogApiClient
{
    public async Task<AuditLogPageResponse> GetLogsAsync(AuditLogQuery query, CancellationToken ct = default)
    {
        var parts = new List<string>
        {
            $"page={query.Page}",
            $"pageSize={query.PageSize}"
        };

        if (query.FromDate.HasValue && query.ToDate.HasValue)
        {
            parts.Add($"fromDate={query.FromDate.Value.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)}");
            parts.Add($"toDate={query.ToDate.Value.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)}");
        }

        if (!string.IsNullOrWhiteSpace(query.ActorType))
        {
            parts.Add($"actorType={Uri.EscapeDataString(query.ActorType.Trim())}");
        }

        if (!string.IsNullOrWhiteSpace(query.Action))
        {
            parts.Add($"action={Uri.EscapeDataString(query.Action.Trim())}");
        }

        if (!string.IsNullOrWhiteSpace(query.EntityType))
        {
            parts.Add($"entityType={Uri.EscapeDataString(query.EntityType.Trim())}");
        }

        if (!string.IsNullOrWhiteSpace(query.Search))
        {
            parts.Add($"search={Uri.EscapeDataString(query.Search.Trim())}");
        }

        var url = "api/audit-logs?" + string.Join("&", parts);
        using var request = CreateAuthorizedRequest(url);
        var result = await SendAsync<AuditLogPageResponse>(request, ct);
        if (result.Items is null || result.Page < 1 || result.PageSize < 1 || result.Total < 0 || result.TotalPages < 1)
        {
            throw new AuthenticationApiException("Dữ liệu nhật ký hệ thống trả về không hợp lệ.");
        }

        return result;
    }

    public async Task<AuditLogDetailResponse> GetDetailAsync(long id, CancellationToken ct = default)
    {
        using var request = CreateAuthorizedRequest($"api/audit-logs/{id}");
        return await SendAsync<AuditLogDetailResponse>(request, ct);
    }

    private HttpRequestMessage CreateAuthorizedRequest(string relativeUrl)
    {
        if (string.IsNullOrWhiteSpace(session.AccessToken))
        {
            throw new AuthenticationApiException(
                "Vui lòng đăng nhập lại để xem nhật ký hệ thống.",
                HttpStatusCode.Unauthorized);
        }

        var request = new HttpRequestMessage(HttpMethod.Get, relativeUrl);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", session.AccessToken);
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
                    HttpStatusCode.Forbidden => "Chỉ quản trị viên mới có quyền xem nhật ký hệ thống.",
                    HttpStatusCode.NotFound => "Không tìm thấy bản ghi nhật ký.",
                    HttpStatusCode.BadRequest => "Điều kiện lọc nhật ký không hợp lệ.",
                    _ => "Không thể tải nhật ký hệ thống. Vui lòng thử lại."
                }, response.StatusCode);
            }

            return await response.Content.ReadFromJsonAsync<T>(ct)
                ?? throw new AuthenticationApiException("Dữ liệu nhật ký hệ thống trả về không hợp lệ.");
        }
        catch (HttpRequestException)
        {
            throw new AuthenticationApiException("Không thể kết nối máy chủ để tải nhật ký hệ thống.");
        }
        catch (JsonException)
        {
            throw new AuthenticationApiException("Dữ liệu nhật ký hệ thống trả về không hợp lệ.");
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new AuthenticationApiException("Máy chủ phản hồi quá chậm. Vui lòng thử lại.", isTimeout: true);
        }
    }
}
