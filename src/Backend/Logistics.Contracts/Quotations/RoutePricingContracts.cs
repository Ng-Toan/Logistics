namespace Logistics.Contracts.Quotations;

public sealed record RouteTariffBand(int ThroughKm, decimal FareVnd);
public sealed record RoutePricingVehicle(long Id, string Name, decimal MaximumWeightKg)
{
    public string Label => $"{Name} · {MaximumWeightKg:0.###} kg";
}
public sealed record RouteTariffInput(long VehicleTypeId, DateTimeOffset EffectiveFrom,
    IReadOnlyList<RouteTariffBand> Bands, decimal ExtraStopVnd)
{
    public Guid OperationId { get; init; }
}
public sealed record RouteTariffResponse(long Id, long VehicleTypeId, string VehicleName,
    DateTimeOffset EffectiveFrom, IReadOnlyList<RouteTariffBand> Bands, decimal ExtraStopVnd);
public sealed record QuotationRouteStop(int Order, string Type, string Address);
public sealed record QuotationRouteBasis(long TariffId, long VehicleTypeId, string VehicleName,
    decimal DistanceKm, decimal FareVnd, int ExtraStops, decimal ExtraStopVnd, IReadOnlyList<QuotationRouteStop> Stops)
{
    public HandlingPriceBasis? Handling { get; init; }
    public decimal TotalVnd => FareVnd + ExtraStops * ExtraStopVnd + (Handling?.TotalVnd ?? 0);
    [System.Text.Json.Serialization.JsonIgnore]
    public string HandlingSummary => Handling is null ? "Chưa ghi nhận lựa chọn/phí Bốc/dỡ trong báo giá cũ." :
        string.Join("\n", Handling.Points.Select(p => $"{p.Order}. {HandlingProviderLabels.Describe(p.Provider)} · {p.WeightKg:0.###} kg · {p.PriceVnd:N0}đ")) + $"\nTổng Bốc/dỡ: {Handling.TotalVnd:N0}đ";
}
public sealed record QuotationRoutePreview(QuotationRouteBasis Route, string Receipt);
