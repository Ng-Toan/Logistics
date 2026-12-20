using Logistics.Contracts.Quotations;
using Logistics.Contracts.RegularCustomers;
using Logistics.Contracts.TransportRequests;

namespace Logistics.Admin.Wpf.Services;

public interface IRegularCustomerApiClient
{
    Task<IReadOnlyList<FrameworkAgreementResponse>> GetAgreementsAsync(
        long? customerId = null,
        CancellationToken cancellationToken = default);

    Task<FrameworkAgreementResponse?> GetActiveAgreementAsync(
        long customerId,
        CancellationToken cancellationToken = default);

    Task<FrameworkAgreementResponse> CreateAgreementAsync(
        CreateFrameworkAgreementRequest request,
        CancellationToken cancellationToken = default);

    Task<FrameworkAgreementResponse> UpdateAgreementAsync(
        long id,
        UpdateFrameworkAgreementRequest request,
        CancellationToken cancellationToken = default);

    Task<FrameworkAgreementResponse> ActivateAgreementAsync(
        long id,
        long rowVersion,
        CancellationToken cancellationToken = default);

    Task<FrameworkAgreementResponse> SuspendAgreementAsync(
        long id,
        long rowVersion,
        string reason,
        CancellationToken cancellationToken = default);

    Task<FrameworkAgreementResponse> ResumeAgreementAsync(
        long id,
        long rowVersion,
        CancellationToken cancellationToken = default);

    Task<FrameworkAgreementResponse> TerminateAgreementAsync(
        long id,
        long rowVersion,
        string reason,
        CancellationToken cancellationToken = default);

    Task<FrameworkAgreementResponse> MarkAgreementExpiredAsync(
        long id,
        long rowVersion,
        CancellationToken cancellationToken = default);

    Task<IReadOnlyList<SavedAddressResponse>> GetSavedAddressesAsync(
        long customerId,
        bool includeInactive = false,
        CancellationToken cancellationToken = default);

    Task<SavedAddressResponse> CreateSavedAddressAsync(
        long customerId,
        UpsertSavedAddressRequest request,
        CancellationToken cancellationToken = default);

    Task<SavedAddressResponse> UpdateSavedAddressAsync(
        long customerId,
        long addressId,
        UpsertSavedAddressRequest request,
        CancellationToken cancellationToken = default);

    Task DeactivateSavedAddressAsync(
        long customerId,
        long addressId,
        long rowVersion,
        CancellationToken cancellationToken = default);

    Task<RequestLocationConfirmationResponse> IssueSavedAddressLocationConfirmationAsync(
        long customerId,
        long addressId,
        Guid clientKey,
        CancellationToken cancellationToken = default);

    Task<IReadOnlyList<OrderTemplateSummaryResponse>> GetTemplatesAsync(
        long customerId,
        bool includeInactive = false,
        CancellationToken cancellationToken = default);

    Task<OrderTemplateDetailResponse> GetTemplateByIdAsync(
        long customerId,
        long templateId,
        CancellationToken cancellationToken = default);

    Task<OrderTemplateDetailResponse> CreateTemplateAsync(
        long customerId,
        UpsertOrderTemplateRequest request,
        CancellationToken cancellationToken = default);

    Task<OrderTemplateDetailResponse> UpdateTemplateAsync(
        long customerId,
        long templateId,
        UpsertOrderTemplateRequest request,
        CancellationToken cancellationToken = default);

    Task DeactivateTemplateAsync(
        long customerId,
        long templateId,
        long rowVersion,
        CancellationToken cancellationToken = default);

    Task<IReadOnlyList<RoutePricingVehicle>> GetRoutePricingVehiclesAsync(
        CancellationToken cancellationToken = default);
}
