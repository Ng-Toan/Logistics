using System.ComponentModel.DataAnnotations;

namespace Logistics.Contracts.TransportRequests;

public sealed class ConfirmRequestLocationRequest : IValidatableObject
{
    public Guid ClientKey { get; init; }
    [Required] public string Address { get; init => field = value?.Trim() ?? string.Empty; } = string.Empty;
    [Required, Range(typeof(decimal), "-90", "90")] [System.Text.Json.Serialization.JsonConverter(typeof(SixDecimalJsonConverter))]
    public decimal? Latitude { get; init; }
    [Required, Range(typeof(decimal), "-180", "180")] [System.Text.Json.Serialization.JsonConverter(typeof(SixDecimalJsonConverter))]
    public decimal? Longitude { get; init; }
    public IEnumerable<ValidationResult> Validate(ValidationContext context)
    {
        if (ClientKey == Guid.Empty) yield return new("Thiếu định danh điểm.", [nameof(ClientKey)]);
        if (Address.Trim().Length < 5) yield return new("Địa chỉ tối thiểu 5 ký tự.", [nameof(Address)]);
        if (Latitude.HasValue && decimal.Round(Latitude.Value, 6) != Latitude.Value)
            yield return new("Vĩ độ tối đa 6 số thập phân.", [nameof(Latitude)]);
        if (Longitude.HasValue && decimal.Round(Longitude.Value, 6) != Longitude.Value)
            yield return new("Kinh độ tối đa 6 số thập phân.", [nameof(Longitude)]);
    }
}
public sealed record RequestLocationConfirmationResponse(string Token, bool IsInServiceArea);
