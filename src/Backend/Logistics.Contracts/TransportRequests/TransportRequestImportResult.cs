namespace Logistics.Contracts.TransportRequests;

// Editable extraction, deliberately separate from the save DTO (no coordinates/IDs/receipts).
public sealed class TransportRequestImportResult
{
    public string Source { get; init; } = "Excel";
    public bool CanPopulateForm { get; init; } = true;
    public bool RequiresReview => true;
    public bool HasErrors => Issues.Any(i => i.Severity == "Error");
    public int? TemplateVersion { get; set; }
    public int RequestRow { get; set; }
    public string? CustomerCode { get; set; }
    public ImportCustomer? Customer { get; set; }
    public DateTimeOffset? RequestedPickupAt { get; set; }
    public DateTimeOffset? RequestedDeliveryAt { get; set; }
    public Dictionary<string, string> RawValues { get; init; } = [];
    public List<ImportedRequestStop> Stops { get; init; } = [];
    public List<ImportedCargoLot> CargoLots { get; init; } = [];
    public List<TransportRequestImportIssue> Issues { get; init; } = [];
}

public sealed record ImportCustomer(long Id, string Code, string Name);
public sealed record TransportRequestImportIssue(string Code, string Severity, string Message,
    string Sheet, int? Row, string? Column, string FieldPath);

public abstract class ImportedRequestRow
{
    public Guid ClientKey { get; init; } = Guid.NewGuid();
    public int Row { get; init; }
    // Original cell contents, including invalid values, keyed by the template header.
    public Dictionary<string, string> RawValues { get; init; } = [];
}

public sealed class ImportedRequestStop : ImportedRequestRow
{
    public string? Code { get; set; }
    public string? StopType { get; set; }
    public int? SequenceNumber { get; set; }
    public string? HandlingProvider { get; set; }
    public string? ContactName { get; set; }
    public string? ContactPhone { get; set; }
    public string? Address { get; set; }
    public DateTimeOffset? WindowStartAt { get; set; }
    public DateTimeOffset? WindowEndAt { get; set; }
    public string? Note { get; set; }
}

public sealed class ImportedCargoLot : ImportedRequestRow
{
    public string? Code { get; set; }
    public string? CargoName { get; set; }
    public string? Unit { get; set; }
    public decimal? Quantity { get; set; }
    public decimal? WeightKg { get; set; }
    // Legacy deserialization only. The current parser deliberately leaves this null.
    public decimal? VolumeM3 { get; set; }
    public decimal? DeclaredValue { get; set; }
    public string? PickupStopCode { get; set; }
    public string? DeliveryStopCode { get; set; }
    public Guid? PickupStopKey { get; set; }
    public Guid? DeliveryStopKey { get; set; }
    public string? HandlingNote { get; set; }
}
