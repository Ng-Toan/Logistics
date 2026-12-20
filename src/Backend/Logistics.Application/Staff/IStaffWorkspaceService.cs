using Logistics.Contracts.Staff;

namespace Logistics.Application.Staff;

public interface IStaffWorkspaceService
{
    Task<StaffProfileResponse> ProfileAsync(CancellationToken ct);
    Task<StaffDashboardResponse> DashboardAsync(CancellationToken ct);
    Task<StaffNotificationResponse> NotificationsAsync(CancellationToken ct);
    Task<StaffNotificationResponse> MarkReadAsync(StaffNotificationReadRequest input, CancellationToken ct);
}
