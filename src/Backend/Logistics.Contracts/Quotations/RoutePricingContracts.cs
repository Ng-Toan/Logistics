namespace Logistics.Contracts.Quotations;

public sealed record RouteTariffBand(int ThroughKm, decimal FareVnd);
public sealed record RoutePricingVehicle(long Id, string Name, decimal MaximumWeightKg)
{
    public string Label => $"{Name} · {MaximumWeightKg:0.###} kg";
}
public sealed record RouteTariffInput(long VehicleTypeId, DateTimeOffset EffectiveFrom,
    IReadOnlyList<RouteTariffBand> Bands, decimal ExtraStopVnd);
public sealed record RouteTariffResponse(long Id, long VehicleTypeId, string VehicleName,
    DateTimeOffset EffectiveFrom, IReadOnlyList<RouteTariffBand> Bands, decimal ExtraStopVnd);
public sealed record QuotationRouteStop(int Order, string Type, string Address);
public sealed record QuotationRouteBasis(long TariffId, long VehicleTypeId, string VehicleName,
    decimal DistanceKm, decimal FareVnd, int ExtraStops, decimal ExtraStopVnd, IReadOnlyList<QuotationRouteStop> Stops);
public sealed record QuotationRoutePreview(QuotationRouteBasis Route, string Receipt);
