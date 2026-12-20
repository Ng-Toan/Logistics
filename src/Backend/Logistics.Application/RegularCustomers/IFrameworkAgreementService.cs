using Logistics.Contracts.RegularCustomers;

namespace Logistics.Application.RegularCustomers;

public interface IFrameworkAgreementService
{
    Task<IReadOnlyList<FrameworkAgreementResponse>> GetListAsync(
        long? customerId = null,
        CancellationToken cancellationToken = default);

    Task<FrameworkAgreementResponse> GetByIdAsync(
        long id,
        CancellationToken cancellationToken = default);

    Task<FrameworkAgreementResponse?> GetActiveForCustomerAsync(
        long customerId,
        CancellationToken cancellationToken = default);

    Task<FrameworkAgreementResponse> CreateAsync(
        CreateFrameworkAgreementRequest request,
        long actorAccountId,
        CancellationToken cancellationToken = default);

    Task<FrameworkAgreementResponse> UpdateAsync(
        long id,
        UpdateFrameworkAgreementRequest request,
        long actorAccountId,
        CancellationToken cancellationToken = default);

    Task<FrameworkAgreementResponse> ActivateAsync(
        long id,
        long rowVersion,
        long actorAccountId,
        CancellationToken cancellationToken = default);

    Task<FrameworkAgreementResponse> SuspendAsync(
        long id,
        FrameworkAgreementReasonRequest request,
        long actorAccountId,
        CancellationToken cancellationToken = default);

    Task<FrameworkAgreementResponse> ResumeAsync(
        long id,
        long rowVersion,
        long actorAccountId,
        CancellationToken cancellationToken = default);

    Task<FrameworkAgreementResponse> TerminateAsync(
        long id,
        FrameworkAgreementReasonRequest request,
        long actorAccountId,
        CancellationToken cancellationToken = default);

    Task<FrameworkAgreementResponse> MarkExpiredAsync(
        long id,
        long rowVersion,
        long actorAccountId,
        CancellationToken cancellationToken = default);
}
