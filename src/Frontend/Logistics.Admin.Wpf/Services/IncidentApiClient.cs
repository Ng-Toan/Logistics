using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Logistics.Contracts.Incidents;

namespace Logistics.Admin.Wpf.Services;

internal interface IIncidentApiClient
{
    Task<IReadOnlyList<IncidentResponse>> ListAsync(CancellationToken cancellationToken = default);
    Task<IncidentResponse> CreateAsync(IncidentCreateRequest request, CancellationToken cancellationToken = default);
    Task<IncidentResponse> UpdateAsync(long id, IncidentUpdateRequest request, CancellationToken cancellationToken = default);
    Task<IncidentResponse> AcceptAsync(long id, IncidentTransitionRequest request, CancellationToken cancellationToken = default);
    Task<IncidentResponse> ResolveAsync(long id, IncidentTransitionRequest request, CancellationToken cancellationToken = default);
    Task<byte[]> DownloadAsync(long id, long fileId, CancellationToken cancellationToken = default);
}

internal sealed class IncidentApiClient(HttpClient http, IAuthenticationSession session) : IIncidentApiClient
{
    public Task<IReadOnlyList<IncidentResponse>> ListAsync(CancellationToken cancellationToken = default)
        => SendAsync<IReadOnlyList<IncidentResponse>>(HttpMethod.Get, "api/incidents", null, cancellationToken);
    public Task<IncidentResponse> CreateAsync(IncidentCreateRequest request, CancellationToken cancellationToken = default)
        => SendAsync<IncidentResponse>(HttpMethod.Post, "api/incidents", request, cancellationToken);
    public Task<IncidentResponse> UpdateAsync(long id, IncidentUpdateRequest request, CancellationToken cancellationToken = default)
        => SendAsync<IncidentResponse>(HttpMethod.Post, $"api/incidents/{id}/updates", request, cancellationToken);
    public Task<IncidentResponse> AcceptAsync(long id, IncidentTransitionRequest request, CancellationToken cancellationToken = default)
        => SendAsync<IncidentResponse>(HttpMethod.Post, $"api/incidents/{id}/accept", request, cancellationToken);
    public Task<IncidentResponse> ResolveAsync(long id, IncidentTransitionRequest request, CancellationToken cancellationToken = default)
        => SendAsync<IncidentResponse>(HttpMethod.Post, $"api/incidents/{id}/resolve", request, cancellationToken);

    public async Task<byte[]> DownloadAsync(long id, long fileId, CancellationToken cancellationToken = default)
    {
        var token = session.AccessToken ?? throw new AuthenticationApiException("Phiên đăng nhập đã hết hạn.");
        using var request = new HttpRequestMessage(HttpMethod.Get, $"api/incidents/{id}/attachments/{fileId}");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        using var response = await http.SendAsync(request, cancellationToken);
        if (!response.IsSuccessStatusCode) throw new AuthenticationApiException("Không thể tải ảnh sự cố.", response.StatusCode);
        return await response.Content.ReadAsByteArrayAsync(cancellationToken);
    }

    private async Task<T> SendAsync<T>(HttpMethod method, string path, object? body, CancellationToken cancellationToken)
    {
        var token = session.AccessToken ?? throw new AuthenticationApiException("Phiên đăng nhập đã hết hạn.");
        var isWrite = method != HttpMethod.Get;
        using var request = new HttpRequestMessage(method, path);
        if (isWrite)
        {
            request.Options.Set(AuthenticatedHttpHandler.NoReplay, true);
        }
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        if (body is not null) request.Content = JsonContent.Create(body);
        try
        {
            using var response = await http.SendAsync(request, cancellationToken);
            if (!response.IsSuccessStatusCode)
            {
                var message = $"Không thể hoàn tất thao tác (HTTP {(int)response.StatusCode}).";
                if ((int)response.StatusCode < 500)
                {
                    try
                    {
                        using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync(cancellationToken));
                        if (json.RootElement.TryGetProperty("detail", out var detail) && detail.ValueKind == JsonValueKind.String)
                            message = detail.GetString() ?? message;
                    }
                    catch (JsonException) { }
                }
                throw new AuthenticationApiException(message, response.StatusCode)
                {
                    OutcomeUnknown = isWrite && (int)response.StatusCode >= 500
                };
            }
            try
            {
                return await response.Content.ReadFromJsonAsync<T>(cancellationToken)
                    ?? throw new AuthenticationApiException("Dữ liệu sự cố trả về không hợp lệ.")
                    {
                        OutcomeUnknown = isWrite
                    };
            }
            catch (JsonException)
            {
                throw new AuthenticationApiException("Không đọc được phản hồi sự cố từ máy chủ. Hãy tải lại để kiểm tra kết quả.")
                {
                    OutcomeUnknown = isWrite
                };
            }
        }
        catch (HttpRequestException)
        {
            throw new AuthenticationApiException("Không thể kết nối máy chủ. Hãy tải lại để kiểm tra kết quả.")
            {
                OutcomeUnknown = isWrite
            };
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new AuthenticationApiException("Máy chủ chưa phản hồi. Hãy tải lại để kiểm tra kết quả.", isTimeout: true)
            {
                OutcomeUnknown = isWrite
            };
        }
    }
}
