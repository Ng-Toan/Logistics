namespace Logistics.Domain.Enums;

public enum TransportRequestStatus
{
    Draft = 1,
    PendingReview = 2,
    RevisionRequired = 3,
    Approved = 4,
    Quoted = 5,
    QuoteAccepted = 6,
    ContractCreated = 7,
    AwaitingDeposit = 8,
    ReadyForDispatch = 9,
    InProgress = 10,
    Completed = 11,
    Cancelled = 12
}