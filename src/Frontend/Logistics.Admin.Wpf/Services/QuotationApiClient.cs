using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Logistics.Contracts.Quotations;
namespace Logistics.Admin.Wpf.Services;
internal sealed class QuotationApiClient(HttpClient http, IAuthenticationSession session) : IQuotationApiClient
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    public Task<IReadOnlyList<RoutePricingVehicle>> GetPricingVehiclesAsync() => GetAsync<IReadOnlyList<RoutePricingVehicle>>("api/route-pricing/vehicles");
    public Task<QuotationRoutePreview> PreviewRoutePriceAsync(long requestId, long vehicleTypeId) =>
        GetAsync<QuotationRoutePreview>($"api/route-pricing/preview?requestId={requestId}&vehicleTypeId={vehicleTypeId}");
    public Task<QuotationDetailResponse> ReviewAsync(long id, string action, object input, string key)
        => WriteAsync<QuotationDetailResponse>(HttpMethod.Post, $"api/quotations/{id}/internal-review/{action}", input, key);

    public Task<QuotationRevisionContext> GetRevisionContextAsync(long id)
        => GetAsync<QuotationRevisionContext>($"api/quotations/{id}/revision-context");
    public Task<QuotationDetailResponse> CreateRevisionAsync(long id, CreateQuotationRevisionRequest input, string key)
        => WriteAsync<QuotationDetailResponse>(HttpMethod.Post, $"api/quotations/{id}/revisions", input, key);
    public Task<QuotationPageResponse> GetPageAsync(QuotationListQuery query)
        => GetAsync<QuotationPageResponse>($"api/quotations?page={query.Page}&pageSize={query.PageSize}" +
            $"&search={Uri.EscapeDataString(query.Search ?? "")}&status={Uri.EscapeDataString(query.Status ?? "")}");
    public Task<QuotationDetailResponse> GetByIdAsync(long id) => GetAsync<QuotationDetailResponse>($"api/quotations/{id}");
    public Task<QuotationEligibleRequestPage> GetEligibleRequestsAsync(string? search, int page)
        => GetAsync<QuotationEligibleRequestPage>($"api/quotations/eligible-requests?page={page}&search={Uri.EscapeDataString(search ?? "")}");
    public Task<QuotationDetailResponse> CreateAsync(CreateQuotationDraftRequest input)
        => WriteAsync<QuotationDetailResponse>(HttpMethod.Post, "api/quotations", input);
    public Task<QuotationDetailResponse> UpdateAsync(long id, UpdateQuotationDraftRequest input)
        => WriteAsync<QuotationDetailResponse>(HttpMethod.Put, $"api/quotations/{id}", input);
    public Task<QuotationDetailResponse> CreateAsync(CreateQuotationDraftRequest input, string key)
        => WriteAsync<QuotationDetailResponse>(HttpMethod.Post, "api/quotations", input, key);
    public Task<QuotationDetailResponse> UpdateAsync(long id, UpdateQuotationDraftRequest input, string key)
        => WriteAsync<QuotationDetailResponse>(HttpMethod.Put, $"api/quotations/{id}", input, key);
    public Task<QuotationDispatchResponse> DispatchAsync(long id, QuotationDispatchRequest input, string key, bool resend)
        => WriteAsync<QuotationDispatchResponse>(HttpMethod.Post, $"api/quotations/{id}/{(resend ? "resend" : "send")}", input, key);
    public Task<QuotationDeliveryResponse> GetDeliveryAsync(long id) => GetAsync<QuotationDeliveryResponse>($"api/quotations/{id}/delivery");
    private async Task<T> WriteAsync<T>(HttpMethod method, string path, object input, string? key = null)
    {
        if (string.IsNullOrWhiteSpace(session.AccessToken))
        {
            throw new AuthenticationApiException("Phiên đăng nhập không còn hợp lệ.");
        }

        using var request = new HttpRequestMessage(method, path);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", session.AccessToken);
        request.Headers.Add("Idempotency-Key", key ?? Guid.NewGuid().ToString("N"));
        request.Content = new StringContent(JsonSerializer.Serialize(input, input.GetType(), Json), System.Text.Encoding.UTF8, "application/json");
        return await ApiWriteTransport.SendJsonAsync<T>(
            http,
            request,
            Json,
            readFallback: "Không tải được báo giá. Vui lòng thử lại.",
            writeFallback: "Không lưu được báo giá.",
            uncertainMessage: "Chưa xác định được kết quả lưu báo giá. Hãy mở lại hoặc tải lại chi tiết để kiểm tra trước khi thử lại.",
            parseValidationErrors: true,
            mapErrorMessage: (status, problem) =>
            {
                if (status == System.Net.HttpStatusCode.ServiceUnavailable)
                {
                    return !string.IsNullOrWhiteSpace(problem.Detail) && !UserFacingError.LooksRaw(problem.Detail)
                        ? problem.Detail
                        : "Chưa xác định được kết quả lưu báo giá. Hãy mở lại hoặc tải lại chi tiết để kiểm tra trước khi thử lại.";
                }

                return problem.FirstValidationError ?? problem.Detail ?? "Không lưu được báo giá.";
            });
    }
    private async Task<T> GetAsync<T>(string path)
    {
        if (string.IsNullOrWhiteSpace(session.AccessToken))
        {
            throw new AuthenticationApiException("Phiên đăng nhập không còn hợp lệ. Vui lòng đăng nhập lại.");
        }

        using var request = new HttpRequestMessage(HttpMethod.Get, path);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", session.AccessToken);
        return await ApiWriteTransport.SendJsonAsync<T>(
            http,
            request,
            Json,
            readFallback: "Không tải được báo giá. Vui lòng thử lại.",
            writeFallback: "Không tải được báo giá. Vui lòng thử lại.",
            uncertainMessage: "Không tải được báo giá. Vui lòng thử lại.",
            mapErrorMessage: (status, problem) =>
            {
                var fallback = status == System.Net.HttpStatusCode.Forbidden
                    ? "Bạn không có quyền quản lý báo giá."
                    : "Không tải được báo giá. Vui lòng thử lại.";
                if ((int)status >= 500 && status != System.Net.HttpStatusCode.ServiceUnavailable)
                {
                    return fallback;
                }

                return problem.FirstValidationError ?? problem.Detail ?? fallback;
            });
    }
}
