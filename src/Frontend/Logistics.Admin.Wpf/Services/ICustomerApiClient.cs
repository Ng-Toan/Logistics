using Logistics.Contracts.Customers;

namespace Logistics.Admin.Wpf.Services;

public interface ICustomerApiClient
{
    Task<IReadOnlyList<Logistics.Contracts.Staff.CustomerLookupItem>> LookupAsync(string? search, CancellationToken token = default)
        => throw new NotSupportedException();

    Task<IReadOnlyList<CustomerResponse>> GetListAsync(
        CancellationToken cancellationToken = default);

    Task<CreateCustomerResponse> CreateAsync(
        CreateCustomerRequest request,
        CancellationToken cancellationToken = default);

    Task<CustomerResponse> UpdateAsync(
        long id,
        UpdateCustomerRequest request,
        CancellationToken cancellationToken = default);
    Task SendVerificationEmailAsync(
        long id,
        CancellationToken cancellationToken = default);
    Task DeactivateAsync(
        long id,
        long rowVersion,
        CancellationToken cancellationToken = default);
}