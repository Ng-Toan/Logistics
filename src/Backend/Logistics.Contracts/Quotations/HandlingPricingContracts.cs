namespace Logistics.Contracts.Quotations;

public static class HandlingProviderValidation
{
    public static string? Error(string? provider, bool required) => provider is "CUSTOMER" or "COMPANY" ? null :
        provider is null && !required ? null : "Chọn bên thực hiện bốc/dỡ tại điểm này.";
}
public sealed record HandlingProviderChoice(string Code, string Label);
public static class HandlingProviderLabels
{
    public static IReadOnlyList<HandlingProviderChoice> Choices { get; } = [new("CUSTOMER", "Khách tự bố trí bốc/dỡ"), new("COMPANY", "Thuê công ty bốc/dỡ")];
    public static string Describe(string? value) => value switch { "CUSTOMER" => "Khách tự bố trí bốc/dỡ", "COMPANY" => "Thuê công ty bốc/dỡ", _ => "Chưa ghi nhận bên bốc/dỡ" };
}
// Each upper bound closes one band (previous bound, ThroughKg]; the first starts strictly above zero.
public static class HandlingPricePresentation
{
    public static string Describe(HandlingPointBasis p) => FormattableString.Invariant($"Bốc/dỡ · {(p.Type is "Pickup" or "PICKUP" ? "Lấy" : "Giao")} {p.Order} · {(p.Address.Length>80?p.Address[..80]+"…":p.Address)} · {p.WeightKg:0.###} kg · trên {p.FromKg:0.###} đến {p.ThroughKg:0.###} kg");
}
public sealed record HandlingTariffBand(decimal ThroughKg, decimal PriceVnd);
public sealed record HandlingTariffInput(DateTimeOffset EffectiveFrom, IReadOnlyList<HandlingTariffBand> Bands)
{
    public Guid OperationId { get; init; }
}
public sealed record HandlingTariffResponse(long Id, DateTimeOffset EffectiveFrom, IReadOnlyList<HandlingTariffBand> Bands);
public sealed record HandlingPointBasis(long StopId, int Order, string Type, string Address, string Provider,
    decimal WeightKg, decimal? FromKg, decimal? ThroughKg, decimal PriceVnd);
public sealed record HandlingPriceBasis(long? TariffId, DateTimeOffset? EffectiveFrom, IReadOnlyList<HandlingPointBasis> Points)
{
    public decimal TotalVnd => Points.Sum(p => p.PriceVnd);
}
