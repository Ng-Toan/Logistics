namespace Logistics.Contracts.TransportRequests;

public sealed record FulfillmentStateChange(long RequestId,string RequestCode,string Before,string After,long RowVersion);
public sealed record FulfillmentMaintenanceFamily(long RequestId,string RequestCode,string Group,string Basis,long RootRowVersion,
    IReadOnlyList<FulfillmentStateChange> Changes,IReadOnlyList<string> Reasons);
public sealed record FulfillmentMaintenancePage(IReadOnlyList<FulfillmentMaintenanceFamily> Families,long? NextAfterId);
public sealed record FulfillmentMaintenancePlan(int FormatVersion,Guid PlanId,string Database,long ActorId,DateTimeOffset PreviewedAt,
    IReadOnlyList<FulfillmentMaintenanceFamily> Families);
public sealed record FulfillmentMaintenanceResult(long RequestId,string Outcome,IReadOnlyList<FulfillmentStateChange> Changes,string Message);
public sealed record FulfillmentMaintenanceReport(Guid PlanId,DateTimeOffset AppliedAt,IReadOnlyList<FulfillmentMaintenanceResult> Families);
