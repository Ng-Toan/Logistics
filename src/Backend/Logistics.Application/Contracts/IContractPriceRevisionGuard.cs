namespace Logistics.Application.Contracts;

// Foundation hook for an explicit price-change command. The caller must own one
// transaction encompassing withdrawal + new quotation draft + command result.
// No Part 2 contract/signing UI or public endpoint is introduced here.
public interface IContractPriceRevisionGuard
{
    Task WithdrawPendingAsync(long requestId, long contractId, long rowVersion,
        long authenticatedAdminId, CancellationToken cancellationToken);
}
