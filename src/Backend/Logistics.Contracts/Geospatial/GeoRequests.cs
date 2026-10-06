using System.ComponentModel.DataAnnotations;

namespace Logistics.Contracts.Geospatial;

public sealed class CoordinateDto : IValidatableObject
{
    [Required]
    public double? Latitude { get; init; }
    [Required]
    public double? Longitude { get; init; }

    public IEnumerable<ValidationResult> Validate(ValidationContext validationContext)
    {
        if (Latitude.HasValue && (!double.IsFinite(Latitude.Value) || Latitude is < -90 or > 90))
            yield return new ValidationResult("Vĩ độ phải nằm trong [-90, 90].", [nameof(Latitude)]);
        if (Longitude.HasValue && (!double.IsFinite(Longitude.Value) || Longitude is < -180 or > 180))
            yield return new ValidationResult("Kinh độ phải nằm trong [-180, 180].", [nameof(Longitude)]);
    }
}

public sealed class GeocodeRequest
{
    [Required]
    [StringLength(1000)]
    public string Address { get; init; } = string.Empty;
}

public sealed class RouteRequest : IValidatableObject
{
    [Required]
    [MinLength(2)]
    public List<CoordinateDto>? Coordinates { get; init; }

    public IEnumerable<ValidationResult> Validate(ValidationContext validationContext)
    {
        if (Coordinates?.Any(point => point is null) == true)
            yield return new ValidationResult("Điểm tọa độ không được null.", [nameof(Coordinates)]);
    }
}
