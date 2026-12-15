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
            throw new AuthenticationApiException("Phiên đăng nhập không còn hợp lệ.");
        using var request = new HttpRequestMessage(method, path);
        request.Options.Set(AuthenticatedHttpHandler.NoReplay, true);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", session.AccessToken);
        request.Headers.Add("Idempotency-Key", key ?? Guid.NewGuid().ToString("N"));
        request.Content = new StringContent(JsonSerializer.Serialize(input, input.GetType(), Json), System.Text.Encoding.UTF8, "application/json");
        using var response = await http.SendAsync(request);
        if (!response.IsSuccessStatusCode)
        {
            var problem = await ApiProblemDetails.ReadAsync(response, default);
            IReadOnlyDictionary<string, string[]>? errors = null;
            try
            {
                using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
                if (document.RootElement.TryGetProperty("errors", out var fields))
                    errors = fields.Deserialize<Dictionary<string, string[]>>(Json);
            }
            catch (Exception e) when (e is JsonException or InvalidOperationException) { }
            throw new AuthenticationApiException((int)response.StatusCode >= 500 && response.StatusCode != System.Net.HttpStatusCode.ServiceUnavailable ? "Máy chủ chưa xử lý được báo giá."
                : problem.FirstValidationError ?? problem.Detail ?? "Không lưu được báo giá.", response.StatusCode)
                { ValidationErrors = errors };
        }
        return await response.Content.ReadFromJsonAsync<T>(Json)
            ?? throw new AuthenticationApiException("Không nhận được kết quả lưu. Hãy mở lại báo giá để kiểm tra trước khi thử lại.");
    }
    private async Task<T> GetAsync<T>(string path)
    {
        if (string.IsNullOrWhiteSpace(session.AccessToken))
            throw new AuthenticationApiException("Phiên đăng nhập không còn hợp lệ. Vui lòng đăng nhập lại.");
        using var request = new HttpRequestMessage(HttpMethod.Get, path);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", session.AccessToken);
        using var response = await http.SendAsync(request);
        if (!response.IsSuccessStatusCode)
        {
            var problem = await ApiProblemDetails.ReadAsync(response, default);
            var fallback = response.StatusCode == System.Net.HttpStatusCode.Forbidden
                ? "Bạn không có quyền quản lý báo giá." : "Không tải được báo giá. Vui lòng thử lại.";
            throw new AuthenticationApiException((int)response.StatusCode >= 500 && response.StatusCode != System.Net.HttpStatusCode.ServiceUnavailable ? fallback :
                problem.FirstValidationError ?? problem.Detail ?? fallback, response.StatusCode);
        }
        return await response.Content.ReadFromJsonAsync<T>(Json)
            ?? throw new AuthenticationApiException("API trả về dữ liệu báo giá rỗng.");
    }
}
