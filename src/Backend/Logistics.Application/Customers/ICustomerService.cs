using Logistics.Contracts.Customers;

namespace Logistics.Application.Customers;

public interface ICustomerService
{
    Task<IReadOnlyList<CustomerResponse>> GetListAsync(
        CancellationToken cancellationToken = default);

    Task<CustomerResponse> GetByIdAsync(
        long id,
        CancellationToken cancellationToken = default);

    Task<CustomerResponse> CreateAsync(
        CreateCustomerRequest request,
        CancellationToken cancellationToken = default);

    Task<CustomerResponse> UpdateAsync(
        long id,
        UpdateCustomerRequest request,
        CancellationToken cancellationToken = default);

    Task DeactivateAsync(
        long id,
        long rowVersion,
        CancellationToken cancellationToken = default);

    Task SendVerificationEmailAsync(
        long id,
        CancellationToken cancellationToken = default);

    Task<CustomerEmailVerificationResult> ProcessEmailVerificationAsync(
        CustomerEmailVerificationDecisionRequest request,
        CancellationToken cancellationToken = default);
    Task EnsureEligibleForRequestAsync(
    long customerId,
    CancellationToken cancellationToken = default);
}