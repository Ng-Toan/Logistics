namespace Logistics.Application.Contracts;

public sealed record PublicDepositPage(string State, string ContractNumber, decimal Amount,
    DateTimeOffset? DueAt, bool CanPay, bool RequiresVerification);
public sealed record DepositPaymentRedirect(string Url, bool Reused);
public sealed record DepositCallbackResult(string RspCode, string Message);

public interface IDepositPaymentService
{
    Task<PublicDepositPage?> ReadPublicAsync(string token, CancellationToken ct);
    Task<DepositPaymentRedirect> BeginAsync(string token, string ipAddress, CancellationToken ct);
    Task<DepositCallbackResult> ProcessIpnAsync(IReadOnlyDictionary<string, string> fields, CancellationToken ct);
    Task<PublicDepositPage?> ReadReturnAsync(IReadOnlyDictionary<string, string> fields, CancellationToken ct);
    Task<ContractDepositState> CheckResultAsync(long contractId, CancellationToken ct);
    Task<int> ExpireDueAsync(CancellationToken ct);
}

// Trip creator integration boundary: begin one transaction, lock the target Request
// (and its root Request for a redelivery) before calling this guard, then insert
// the Trip and commit in that same transaction. Never treat a client-supplied
// payment status as evidence. The database INSERT trigger is a final backstop.
public interface ITripDepositGuard
{
    Task EnsureEligibleAsync(long requestId, CancellationToken ct);
}
