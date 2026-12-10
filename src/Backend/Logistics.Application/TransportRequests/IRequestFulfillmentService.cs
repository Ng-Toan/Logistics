using Logistics.Contracts.TransportRequests;

namespace Logistics.Application.TransportRequests;

public interface IRequestFulfillmentService
{
    Task<RequestFulfillment> ReadAsync(long requestId,CancellationToken ct=default);
    Task<IReadOnlyDictionary<long,RequestFulfillment>> ReadManyAsync(IReadOnlyCollection<long> requestIds,CancellationToken ct=default);
    // Caller owns the write transaction. Returns NORMAL root after locking its chain and current contract.
    // On any failure the caller must roll back/dispose that transaction before further database work.
    // This is evidence for a payment command, not authorization or confirmation that money was received.
    Task<RequestFulfillment> ReadForUpdateAsync(long requestId,CancellationToken ct=default);
    // Payment caller must own the transaction and save authoritative payment records first.
    // Resolves to the NORMAL root; rechecks evidence/current contract/actual receipts under locks.
    // No HTTP/manual-close endpoint. The caller owns command idempotency and rollback on failure.
    Task<RequestFulfillment> CloseAfterPaymentAsync(long requestId,long rootRowVersion,string basis,long actor,CancellationToken ct=default);
    // Internal gateway path. Requires a persisted verified callback for the same current contract.
    Task<RequestFulfillment> CloseAfterVerifiedGatewayPaymentAsync(long requestId,long rootRowVersion,string basis,long paymentId,CancellationToken ct=default);
    Task<RequestFulfillment> ReconcileAsync(long requestId,ReconcileRequestFulfillment input,long actor,CancellationToken ct=default);
}
