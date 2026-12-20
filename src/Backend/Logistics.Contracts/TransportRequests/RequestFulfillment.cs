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
    public bool ScopeDispatched { get; init; }
    public bool RootDispatched { get; init; }
    public string? ExpectedStatus { get; init; }
    public string? RootExpectedStatus { get; init; }
    public bool ScopeObligationsComplete { get; init; }
    public bool ScopeTripsCompleted { get; init; }
    public bool RootObligationsComplete { get; init; }
    public bool RootTripsCompleted { get; init; }
    public long? CurrentContractId { get; init; }
    public long? CurrentContractRowVersion { get; init; }
    public bool CurrentContractActive { get; init; }
    public long? FrameworkAgreementId { get; init; }
    public string? FrameworkAgreementNumber { get; init; }
    public decimal? AgreedTotalAmount { get; init; }
    public bool FrameworkSettlementReady { get; init; }
    public string Basis { get; init; } = "";
    public DateTimeOffset EvaluatedAt { get; init; }
    public IReadOnlyList<string> Issues { get; init; } = [];
    public IReadOnlyList<FulfillmentLine> RootLines { get; init; } = [];
    public IReadOnlyList<FulfillmentLine> ScopeLines { get; init; } = [];
    public IReadOnlyList<FulfillmentExecution> Executions { get; init; } = [];
    public bool TransportCompleted => Issues.Count == 0 && RootStarted && RootObligationsComplete && RootTripsCompleted;
    public bool NeedsStatusReconciliation => RootExpectedStatus!=null&&RootStatus!=RootExpectedStatus
        || RootStatus=="COMPLETED"&&!TransportCompleted
        || (RootStatus is "READY_FOR_DISPATCH" or "DISPATCHED")&&RootStarted
        || RootStatus=="READY_FOR_DISPATCH"&&!RootStarted&&RootDispatched
        || RootStatus=="DISPATCHED"&&!RootStarted&&!RootDispatched
        || RootStatus=="IN_PROGRESS"&&(!RootStarted||TransportCompleted);
    // Business progress and data warnings are separate. Keep ProgressCode for existing consumers.
    public string ExecutionProgressCode => RootRequestId is null||NeedsStatusReconciliation ? "Unknown"
        : RootStatus is "COMPLETED" or "CLOSED" && TransportCompleted ? "Completed"
        : RootStatus=="IN_PROGRESS"&&Executions.Any(e=>e.IsSupplement&&e.Started&&!e.OperationallyCompleted&&e.TripStatus is "IN_PROGRESS" or "PAUSED")?"RedeliveryInProgress"
        : RootStatus=="IN_PROGRESS"&&Executions.Any(e=>e.TripStatus=="FAILED")&&!RootObligationsComplete?"IncidentInterrupted"
        : RootStatus=="IN_PROGRESS"&&RootStarted ? Issues.Count==0&&RootLines.Any(l=>l.RemainingQuantity>0||l.RemainingWeightKg>0) ? "OutstandingCargo" : "InProgress"
        : RootStatus=="DISPATCHED"&&RootDispatched ? "Dispatched"
        : RootStatus=="READY_FOR_DISPATCH"&&!RootStarted&&!RootDispatched&&Issues.Count==0 ? "NotStarted" : "Unknown";
    public IReadOnlyList<string> CompletionBlockers => Issues.Concat(!RootStarted?["TransportNotStarted"]:Array.Empty<string>())
        .Concat(!RootObligationsComplete?["OutstandingCargo"]:Array.Empty<string>())
        .Concat(!RootTripsCompleted?["PendingOperationalCompletion"]:Array.Empty<string>()).ToArray();
    public IReadOnlyList<string> CollectionBlockers => CompletionBlockers
        .Concat(RootStatus != "COMPLETED" ? ["RequestNotCompleted"] : Array.Empty<string>())
        .Concat(FrameworkAgreementId.HasValue
            ? (!FrameworkSettlementReady ? ["FrameworkAgreementNeedsReview"] : Array.Empty<string>())
            : (!CurrentContractActive ? ["CurrentContractNeedsReview"] : Array.Empty<string>()))
        .ToArray();
    // Read evidence only. A payment command MUST lock/re-read this basis and the current contract or framework agreement in its transaction.
    public bool CanAssessFinalCollection => TransportCompleted && RootStatus == "COMPLETED"
        && (CurrentContractActive || FrameworkSettlementReady);
    public string ProgressCode => Issues.Count > 0||NeedsStatusReconciliation ? "NeedsReview" : TransportCompleted ? "Completed" : !RootStarted ? RootDispatched ? "Dispatched" : "NotStarted"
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
