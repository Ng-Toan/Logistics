using Logistics.Contracts.Quotations;
namespace Logistics.Admin.Wpf.Services;
public interface IQuotationApiClient
{
    Task<IReadOnlyList<RoutePricingVehicle>> GetPricingVehiclesAsync() => Task.FromResult<IReadOnlyList<RoutePricingVehicle>>([]);
    Task<QuotationRoutePreview> PreviewRoutePriceAsync(long requestId, long vehicleTypeId) => throw new NotSupportedException();
    Task<QuotationDetailResponse> ReviewAsync(long id, string action, object input, string key) => throw new NotSupportedException();

    Task<QuotationRevisionContext> GetRevisionContextAsync(long id)
        => throw new NotSupportedException("Provider bản chỉnh sửa chưa được nối.");
    Task<QuotationDetailResponse> CreateRevisionAsync(long id, CreateQuotationRevisionRequest input, string key)
        => throw new NotSupportedException("Provider bản chỉnh sửa chưa được nối.");
    Task<QuotationDetailResponse> CreateAsync(CreateQuotationDraftRequest input);
    Task<QuotationEligibleRequestPage> GetEligibleRequestsAsync(string? search, int page);
    Task<QuotationPageResponse> GetPageAsync(QuotationListQuery query);
    Task<QuotationDetailResponse> GetByIdAsync(long id);
    Task<QuotationDetailResponse> UpdateAsync(long id, UpdateQuotationDraftRequest input);
    Task<QuotationDetailResponse> CreateAsync(CreateQuotationDraftRequest input, string key) => CreateAsync(input);
    Task<QuotationDetailResponse> UpdateAsync(long id, UpdateQuotationDraftRequest input, string key) => UpdateAsync(id, input);
    Task<QuotationDispatchResponse> DispatchAsync(long id, QuotationDispatchRequest input, string key, bool resend)
        => throw new NotSupportedException("Provider gửi báo giá chưa được nối.");
    Task<QuotationDeliveryResponse> GetDeliveryAsync(long id)
        => throw new NotSupportedException("Provider trạng thái email chưa được nối.");
}
