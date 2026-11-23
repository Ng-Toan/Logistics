using Logistics.Domain.Enums;

namespace Logistics.Application.Staff;

public interface IStaffWorkflowActor
{
    long? AccountId { get; }
    AccountRole? Role { get; }
}

public sealed class StaffWorkflowOptions
{
    public bool Enabled { get; init; }
}
