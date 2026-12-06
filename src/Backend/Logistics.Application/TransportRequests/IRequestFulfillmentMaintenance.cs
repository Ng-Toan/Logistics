using Logistics.Contracts.TransportRequests;

namespace Logistics.Application.TransportRequests;

// One-time upgrade tool. No GET mutation or periodic/business reconciliation module.
public interface IRequestFulfillmentMaintenance
{
    Task<FulfillmentMaintenancePage> PreviewAsync(long actor,long afterId=0,int pageSize=100,CancellationToken ct=default);
    Task<FulfillmentMaintenanceReport> ApplyAsync(FulfillmentMaintenancePlan plan,long actor,string reason,CancellationToken ct=default);
}
