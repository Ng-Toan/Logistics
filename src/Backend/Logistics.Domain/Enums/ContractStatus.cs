namespace Logistics.Domain.Enums;

public enum ContractStatus
{
    Draft = 1,
    PendingConfirmation = 2,
    Active = 7,
    Rejected = 4,
    RevisionRequested = 5,
    Superseded = 9,
    ExpiredUnpaidDeposit = 10
}
