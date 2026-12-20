using Logistics.Contracts.RegularCustomers;
using Logistics.Contracts.TransportRequests;

namespace Logistics.Application.RegularCustomers;

public interface ICustomerSavedAddressService
{
    Task<IReadOnlyList<SavedAddressResponse>> GetListAsync(
        long customerId,
        bool includeInactive = false,
        CancellationToken cancellationToken = default);

    Task<SavedAddressResponse> CreateAsync(
        long customerId,
        UpsertSavedAddressRequest request,
        long actorAccountId,
        CancellationToken cancellationToken = default);

    Task<SavedAddressResponse> UpdateAsync(
        long customerId,
        long addressId,
        UpsertSavedAddressRequest request,
        long actorAccountId,
        CancellationToken cancellationToken = default);

    Task DeactivateAsync(
        long customerId,
        long addressId,
        long rowVersion,
        long actorAccountId,
        CancellationToken cancellationToken = default);

    Task<RequestLocationConfirmationResponse> IssueLocationConfirmationAsync(
        long customerId,
        long addressId,
        Guid clientKey,
        CancellationToken cancellationToken = default);
}
