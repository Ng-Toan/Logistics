namespace Logistics.Contracts.TransportRequests;

public sealed record RequestFulfillment
{
    public long RequestId { get; init; }
    public string RequestStatus { get; init; } = "";
    public long RequestRowVersion { get; init; }
    public long? RootRequestId { get; init; }
    public string? RootRequestCode { get; init; }
    public string? RootStatus { get; init; }
    public long RootRowVersion { get; init; }
    public bool ScopeStarted { get; init; }
    public bool RootStarted { get; init; }
    public bool ScopeObligationsComplete { get; init; }
    public bool ScopeTripsCompleted { get; init; }
    public bool RootObligationsComplete { get; init; }
    public bool RootTripsCompleted { get; init; }
    public long? CurrentContractId { get; init; }
    public long? CurrentContractRowVersion { get; init; }
    public bool CurrentContractActive { get; init; }
    public string Basis { get; init; } = "";
    public DateTimeOffset EvaluatedAt { get; init; }
    public IReadOnlyList<string> Issues { get; init; } = [];
    public IReadOnlyList<FulfillmentLine> RootLines { get; init; } = [];
    public IReadOnlyList<FulfillmentLine> ScopeLines { get; init; } = [];
    public IReadOnlyList<FulfillmentExecution> Executions { get; init; } = [];
    public bool TransportCompleted => Issues.Count == 0 && RootStarted && RootObligationsComplete && RootTripsCompleted;
    public bool NeedsStatusReconciliation => RootStatus=="COMPLETED"&&!TransportCompleted
        || RootStatus=="READY_FOR_DISPATCH"&&RootStarted || RootStatus=="IN_PROGRESS"&&TransportCompleted;
    public IReadOnlyList<string> CompletionBlockers => Issues.Concat(!RootStarted?["TransportNotStarted"]:Array.Empty<string>())
        .Concat(!RootObligationsComplete?["OutstandingCargo"]:Array.Empty<string>())
        .Concat(!RootTripsCompleted?["PendingOperationalCompletion"]:Array.Empty<string>()).ToArray();
    public IReadOnlyList<string> CollectionBlockers=>CompletionBlockers.Concat(RootStatus!="COMPLETED"?["RequestNotCompleted"]:Array.Empty<string>())
        .Concat(!CurrentContractActive?["CurrentContractNeedsReview"]:Array.Empty<string>()).ToArray();
    // Read evidence only. A payment command MUST lock/re-read this basis and the current contract in its transaction.
    public bool CanAssessFinalCollection => TransportCompleted && RootStatus == "COMPLETED" && CurrentContractActive;
    public string ProgressCode => Issues.Count > 0||NeedsStatusReconciliation ? "NeedsReview" : TransportCompleted ? "Completed" : !RootStarted ? "NotStarted"
        : RootLines.Any(l=>l.UncollectedQuantity>0||l.UncollectedWeightKg>0) ? "Uncollected"
        : !RootObligationsComplete ? "RedeliveryRequired" : "AwaitingOperationalCompletion";
}

public sealed record FulfillmentLine(long LotId,string CargoCode,string CargoName,string Unit,
    decimal Quantity,decimal WeightKg,decimal DeliveredQuantity,decimal DeliveredWeightKg,
    decimal RemainingQuantity,decimal RemainingWeightKg,decimal UncollectedQuantity,decimal UncollectedWeightKg,
    decimal OnVehicleQuantity,decimal OnVehicleWeightKg,decimal AtWarehouseQuantity,decimal AtWarehouseWeightKg,
    decimal OrganizedQuantity,decimal OrganizedWeightKg);

public sealed record FulfillmentExecution(long RequestId,string RequestCode,string RequestStatus,bool IsSupplement,
    long? TripId,string? TripCode,string? TripStatus,string DeliveryOutcome,bool Started,bool OperationallyCompleted);

public sealed record ReconcileRequestFulfillment(long RowVersion,Guid CommandId,string Basis,string Reason);
