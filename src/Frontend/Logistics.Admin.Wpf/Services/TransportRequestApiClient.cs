using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Logistics.Contracts.TransportRequests;

namespace Logistics.Admin.Wpf.Services;

internal sealed class TransportRequestApiClient(
    HttpClient httpClient,
    IAuthenticationSession session)
    : ITransportRequestApiClient
{
    private static readonly JsonSerializerOptions JsonOptions =
        new(JsonSerializerDefaults.Web);

    public Task<TransportRequestPageResponse> GetPageAsync(TransportRequestListQuery query,
        CancellationToken cancellationToken = default) => SendAsync<TransportRequestPageResponse>(HttpMethod.Get,
        $"api/transport-requests?page={query.Page}&pageSize={query.PageSize}&search={Uri.EscapeDataString(query.Search ?? "")}&status={Uri.EscapeDataString(query.Status ?? "")}" +
        (query.CustomerId.HasValue ? $"&customerId={query.CustomerId}" : ""), null, cancellationToken);

    public Task<TransportRequestDetailResponse> SubmitAsync(long id, SubmitTransportRequestRequest request,
        CancellationToken cancellationToken = default) => SendAsync<TransportRequestDetailResponse>(HttpMethod.Post,
        $"api/transport-requests/{id}/submit", request, cancellationToken);

    public Task<RequestLocationConfirmationResponse> ConfirmLocationAsync(ConfirmRequestLocationRequest request,
        CancellationToken cancellationToken = default) => SendAsync<RequestLocationConfirmationResponse>(HttpMethod.Post,
        "api/transport-requests/location-confirmations", request, cancellationToken);

    public async Task<IReadOnlyList<TransportRequestSummaryResponse>> GetListAsync(
        CancellationToken cancellationToken = default)
    {
        return (await GetPageAsync(new(), cancellationToken)).Items;
    }

    public Task<TransportRequestDetailResponse> GetByIdAsync(
        long id,
        CancellationToken cancellationToken = default)
    {
        return SendAsync<TransportRequestDetailResponse>(
            HttpMethod.Get,
            $"api/transport-requests/{id}",
            null,
            cancellationToken);
    }

    public Task<TransportRequestDetailResponse> CreateDraftAsync(
        CreateTransportRequestDraftRequest request,
        CancellationToken cancellationToken = default)
    {
        return SendAsync<TransportRequestDetailResponse>(
            HttpMethod.Post,
            "api/transport-requests",
            request,
            cancellationToken);
    }

    public Task<TransportRequestDetailResponse> UpdateDraftAsync(
        long id,
        UpdateTransportRequestDraftRequest request,
        CancellationToken cancellationToken = default)
    {
        return SendAsync<TransportRequestDetailResponse>(
            HttpMethod.Put,
            $"api/transport-requests/{id}",
            request,
            cancellationToken);
    }

    private async Task<T> SendAsync<T>(
        HttpMethod method,
        string path,
        object? body,
        CancellationToken cancellationToken)
    {
        var accessToken = session.AccessToken;

        if (string.IsNullOrWhiteSpace(accessToken))
        {
            throw new AuthenticationApiException(
                "Phiên đăng nhập không còn hợp lệ. Vui lòng đăng nhập lại.");
        }

        using var request = new HttpRequestMessage(method, path);

        request.Headers.Authorization =
            new AuthenticationHeaderValue("Bearer", accessToken);

        if (body is not null)
        {
            // Chụp dữ liệu một lần để lần refresh không gửi body khác.
            var json = JsonSerializer.Serialize(
                body,
                body.GetType(),
                JsonOptions);

            HttpContent CreateContent() => new StringContent(
                json,
                Encoding.UTF8,
                "application/json");

            request.Content = CreateContent();

            request.Options.Set(
                AuthenticatedHttpHandler.RefreshContent,
                CreateContent);
        }

        try
        {
            using var response = await httpClient.SendAsync(
                request,
                cancellationToken);

            if (!response.IsSuccessStatusCode)
            {
                var problem = await ApiProblemDetails.ReadAsync(
                    response,
                    cancellationToken);

                var fallback = response.StatusCode switch
                {
                    HttpStatusCode.Unauthorized =>
                        "Phiên đăng nhập đã hết hạn. Vui lòng đăng nhập lại.",

                    HttpStatusCode.Forbidden =>
                        "Tài khoản không có quyền quản lý yêu cầu vận chuyển.",

                    HttpStatusCode.NotFound =>
                        "Không tìm thấy yêu cầu vận chuyển.",

                    HttpStatusCode.Conflict =>
                        "Dữ liệu đã thay đổi hoặc gặp xung đột. " +
                        "Vui lòng tải lại trước khi lưu.",

                    HttpStatusCode.BadRequest =>
                        "Dữ liệu yêu cầu không hợp lệ.",

                    HttpStatusCode.ServiceUnavailable =>
                        "Chưa kiểm tra được vùng phục vụ.",

                    _ => "Không xử lý được yêu cầu vận chuyển. " +
                         $"Mã HTTP: {(int)response.StatusCode}."
                };

                var message =
                    problem.FirstValidationError
                    ?? problem.Detail
                    ?? fallback;

                IReadOnlyDictionary<string, string[]>? fieldErrors = null;
                try
                {
                    using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync(cancellationToken));
                    if (document.RootElement.TryGetProperty("errors", out var errors) && errors.ValueKind == JsonValueKind.Object)
                        fieldErrors = errors.EnumerateObject().ToDictionary(p => p.Name,
                            p => p.Value.EnumerateArray().Where(v => v.ValueKind == JsonValueKind.String).Select(v => v.GetString()!).ToArray());
                }
                catch (Exception e) when (e is JsonException or InvalidOperationException) { }
                throw new AuthenticationApiException(
                    message,
                    response.StatusCode) { ValidationErrors = fieldErrors };
            }

            return await response.Content.ReadFromJsonAsync<T>(
                JsonOptions,
                cancellationToken)
                ?? throw new AuthenticationApiException(
                    "API trả về dữ liệu rỗng hoặc không hợp lệ.");
        }
        catch (TaskCanceledException)
            when (!cancellationToken.IsCancellationRequested)
        {
            throw new AuthenticationApiException(
                "Máy chủ phản hồi quá lâu. Nếu vừa lưu, hãy kiểm tra " +
                "lại danh sách hoặc chi tiết trước khi gửi lại.");
        }
        catch (HttpRequestException)
        {
            throw new AuthenticationApiException(
                "Không nhận được kết quả từ API Logistics. Nếu vừa lưu, " +
                "hãy kiểm tra lại dữ liệu trước khi gửi lại.");
        }
        catch (JsonException)
        {
            throw new AuthenticationApiException(
                "Không đọc được dữ liệu API trả về. " +
                "Nếu vừa lưu, hãy kiểm tra lại dữ liệu trước khi gửi lại.");
        }
    }
}
