namespace Logistics.Domain.Enums;

public enum TripStatus
{
    WaitingAssignment = 1,
    AwaitingDriverResponse = 2,
    Assigned = 3,
    InProgress = 4,
    Paused = 5,
    AwaitingReconciliation = 6,
    Completed = 7
}
