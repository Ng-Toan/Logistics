namespace Logistics.Domain.Enums;

public enum TransportRequestStatus
{
    Draft = 1,
    PendingReview = 2,
    Approved = 4,
    Rejected = 13,
    ReadyForDispatch = 9,
    Dispatched = 15,
    InProgress = 10,
    Completed = 11,
    Closed = 14,
    Cancelled = 12
}
