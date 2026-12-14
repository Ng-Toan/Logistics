namespace Logistics.Contracts.Trips;

public sealed record RedeliveryRecord(long RequestId,string RequestCode,string Customer,string Status,
    long? ParentRequestId,string? ParentRequestCode,long? RootRequestId,string? RootRequestCode,
    long? TripId,string? TripCode,string? TripStatus)
{ public long? SourceTripId { get; init; } public string? SourceTripCode { get; init; } }

public sealed record FailTripCommand(long RowVersion,Guid CommandId,long IncidentId);
public sealed record TripFailureIncident(long Id,DateTimeOffset ReportedAt,string Description,string ContinuationStatus);
public sealed record TripFailureCheck(long TripId,long RowVersion,string Status,DateTimeOffset? FailedAt,
    long? FailedByAccountId,long? FailureIncidentId,IReadOnlyList<TripFailureIncident> Incidents,IReadOnlyList<string> Issues)
{ public bool CanFail=>Status=="InProgress"&&FailedAt==null&&Incidents.Count>0&&Issues.Count==0; }

public sealed record TripCompletionCheck(long TripId,long RowVersion,string DeliveryOutcome,
    string? PerformedDriverName,DateTimeOffset? WorkCompletedAt,DateTimeOffset? CompletedAt,
    long? CompletedByAccountId,IReadOnlyList<string> Issues,string? CompletedByName=null)
{ public bool CanComplete=>CompletedAt==null&&Issues.Count==0; }
public sealed record WarehouseSource(long ItemId,long RowVersion,long TripId,string TripCode,long RequestId,string RequestCode,
    string Customer,string CargoCode,string CargoName,string Unit,decimal Quantity,decimal? WeightKg,
    decimal ReservedQuantity,decimal ReservedWeightKg,string Status,string DeliveryAddress,
    IReadOnlyList<RedeliveryLink> Children,long? RootRequestId=null,string? RootRequestCode=null,long? RootContractId=null,string? RootContractCode=null)
{
    public string SourceKind { get; init; }="WarehouseReturn";
    public string? PickupAddress { get; init; }
    public string? OriginalPickupContactName { get; init; }
    public string? OriginalPickupContactPhone { get; init; }
    public long? PickupStopId { get; init; }
    public decimal? ConfirmedQuantity=>SourceKind=="WarehouseReturn"&&Status=="Confirmed"?Quantity:null;
    public decimal AvailableQuantity=>Status=="Confirmed"?Quantity-ReservedQuantity:0;
    public decimal? AvailableWeightKg=>Status=="Confirmed"?WeightKg-ReservedWeightKg:0;
}
public sealed record RedeliveryLink(long RequestId,string RequestCode,string Status,long? TripId,decimal Quantity,decimal WeightKg,string? TripCode=null,string? TripStatus=null);
// VolumeM3 is optional legacy payload compatibility; current writes ignore it and preserve stored archive values.
public sealed record RedeliveryLine(long SourceItemId,long SourceVersion,decimal Quantity,decimal WeightKg,decimal? VolumeM3 = null,string SourceKind="WarehouseReturn");
public sealed record CreateRedelivery(Guid CommandId,long ParentRequestId,IReadOnlyList<RedeliveryLine> Items,
    DateTimeOffset? RequestedDeliveryAt=null,[WarehouseContactName] string? PickupContactName=null,string? PickupContactPhone=null,
    bool ConfirmOriginalStock=false);

public static class WarehouseRedeliveryRules
{
    public const string ContactNameMessage="Nhập người liên hệ tại Kho, tối đa 150 ký tự sau khi bỏ khoảng trắng đầu/cuối.";
    public static bool ValidContactName(string? value)=>value?.Trim().Length is >0 and <=150;
    public static bool ValidBalance(decimal quantity,decimal weight)=>quantity>=0&&weight>=0&&(quantity==0)==(weight==0);
    public const string BalanceMessage="Số dư lượng và kg phải cùng dương hoặc cùng bằng 0. Cần đối chiếu nguồn; không tự quy đổi kg theo số lượng.";
}
public sealed class WarehouseContactNameAttribute:System.ComponentModel.DataAnnotations.ValidationAttribute
{
    public WarehouseContactNameAttribute():base(WarehouseRedeliveryRules.ContactNameMessage){}
    public override bool IsValid(object? value)=>WarehouseRedeliveryRules.ValidContactName(value as string);
}
public sealed record RedeliveryAction(long RowVersion,Guid CommandId,string? Reason=null,bool ConfirmOriginalStock=false);
public sealed record ResizeRedelivery(long RowVersion,Guid CommandId,IReadOnlyList<RedeliveryLine> Items);
public sealed record WarehouseWeightMeasurement(long SourceVersion,Guid CommandId,decimal WeightKg,string Basis);
public sealed record RedeliverySaved(long RequestId,string RequestCode,string Status,long RowVersion,IReadOnlyList<RedeliveryLine>? Items=null)
{ public bool OriginalStockConfirmed { get; init; }=true; }
