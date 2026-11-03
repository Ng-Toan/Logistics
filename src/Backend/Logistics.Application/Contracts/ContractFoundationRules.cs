using Logistics.Domain.Enums;
namespace Logistics.Application.Contracts;

public enum CurrentContractState { None, Resolved, NeedsReview }
public sealed record ContractIdentity(long Id, ContractStatus Status, DateTimeOffset? AcceptedAt = null);
public sealed record CurrentContractResolution(CurrentContractState State, long? ContractId, string? Reason)
{
    // Callers must test State, never interpret a null ID alone as "no ACTIVE contract".
    public bool CanProceed => State != CurrentContractState.NeedsReview;
}
public interface ICurrentContractReader
{
    Task<CurrentContractResolution> ReadAsync(long requestId, CancellationToken cancellationToken);
}
public static class ContractFoundationRules
{
    public static CurrentContractResolution Resolve(long? pointer, IReadOnlyList<ContractIdentity> contracts)
    {
        if(contracts.Any(c=>c.AcceptedAt.HasValue&&c.Status is not (ContractStatus.Active or ContractStatus.ExpiredUnpaidDeposit)))
            return new(CurrentContractState.NeedsReview,null,"Lịch sử có mốc ký nhưng trạng thái không phù hợp; cần đối soát, không suy ra chưa có hợp đồng đã ký.");
        if (contracts.Count == 0)
            return pointer is null ? new(CurrentContractState.None, null, null)
                : new(CurrentContractState.NeedsReview, null, "Pointer không có hợp đồng tương ứng.");
        if (pointer is null && contracts.All(c => c.Status is ContractStatus.Superseded or ContractStatus.Rejected))
            return new(CurrentContractState.None, null, null); // Explicitly historical, not an inferred current.
        if (pointer is null || !contracts.Any(c => c.Id == pointer))
            return new(CurrentContractState.NeedsReview, null, "Hợp đồng cũ chưa được xác định bản hiện hành; cần đối soát.");
        if (contracts.Any(c => (c.Status is ContractStatus.Active or ContractStatus.ExpiredUnpaidDeposit) && c.Id != pointer))
            return new(CurrentContractState.NeedsReview, null, "Có hợp đồng đã ký khác; cần đối soát bản hiện hành.");
        if (contracts.Single(c => c.Id == pointer).Status is not (ContractStatus.Draft or ContractStatus.PendingConfirmation or ContractStatus.Active or ContractStatus.ExpiredUnpaidDeposit))
            return new(CurrentContractState.NeedsReview, null, "Trạng thái hợp đồng hiện hành không phù hợp.");
        return new(CurrentContractState.Resolved, pointer, null);
    }

}
