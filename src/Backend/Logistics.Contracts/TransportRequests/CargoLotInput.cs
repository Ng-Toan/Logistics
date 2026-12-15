using System.ComponentModel.DataAnnotations;

namespace Logistics.Contracts.TransportRequests;

public sealed class CargoLotInput : IValidatableObject
{
    // Correlation identity for this payload; never derived from list position.
    public Guid ClientKey { get; init; } = Guid.NewGuid();
    // Null khi thêm mới; có giá trị khi sửa lô đã lưu.
    [Range(typeof(long), "1", "9223372036854775807")]
    public long? Id { get; init; }

    [Required(ErrorMessage = "Vui lòng nhập tên hàng.")]
    [StringLength(
        200,
        ErrorMessage = "Tên hàng tối đa 200 ký tự.")]
    [RequestName(false)]
    public string CargoName { get; init => field = value?.Trim() ?? string.Empty; } = string.Empty;

    [Required(ErrorMessage = "Vui lòng nhập đơn vị.")]
    [StringLength(
        30,
        ErrorMessage = "Đơn vị tối đa 30 ký tự.")]
    public string Unit { get; init => field = value?.Trim() ?? string.Empty; } = string.Empty;

    public Guid PickupStopKey { get; init; }

    public Guid DeliveryStopKey { get; init; }

    [Required(ErrorMessage = "Vui lòng nhập số lượng.")]
    [System.Text.Json.Serialization.JsonConverter(typeof(ThreeDecimalJsonConverter))]
    public decimal? Quantity { get; init; }

    [Required(ErrorMessage = "Vui lòng nhập khối lượng.")]
    [System.Text.Json.Serialization.JsonConverter(typeof(ThreeDecimalJsonConverter))]
    public decimal? WeightKg { get; init; }

    // Legacy storage compatibility only; ignored by current business validation/writes.
    // Keep null serialization stable for historical proposal fingerprints/confirmed-command replay.
    public decimal? VolumeM3 { get; init; }

    [System.Text.Json.Serialization.JsonConverter(typeof(TwoDecimalJsonConverter))]
    public decimal? DeclaredValue { get; init; }

    public string? HandlingNote { get; init; }

    public IEnumerable<ValidationResult> Validate(
        ValidationContext validationContext)
    {
        if (ClientKey == Guid.Empty)
            yield return new ValidationResult("Lô phải có khóa nhận diện.", [nameof(ClientKey)]);
        if (PickupStopKey == Guid.Empty)
        {
            yield return new ValidationResult(
                "Vui lòng chọn điểm lấy.",
                new[] { nameof(PickupStopKey) });
        }

        if (DeliveryStopKey == Guid.Empty)
        {
            yield return new ValidationResult(
                "Vui lòng chọn điểm giao.",
                new[] { nameof(DeliveryStopKey) });
        }

        if (PickupStopKey != Guid.Empty
            && PickupStopKey == DeliveryStopKey)
        {
            yield return new ValidationResult(
                "Điểm lấy và điểm giao phải là hai điểm khác nhau.",
                new[] { nameof(PickupStopKey), nameof(DeliveryStopKey) });
        }

        foreach (var field in new[]
        {
            (Name: nameof(Quantity), Value: Quantity),
            (Name: nameof(WeightKg), Value: WeightKg)
        })
        {
            if (field.Value is not decimal value)
            {
                continue;
            }

            // PostgreSQL numeric(14,3): 11 chữ số nguyên,
            // tối đa 3 chữ số thập phân.
            if (value <= 0
                || value > 99999999999.999m
                || decimal.Round(value, 3) != value)
            {
                yield return new ValidationResult(
                    $"{(field.Name == nameof(Quantity) ? "Số lượng" : "Tổng khối lượng lô")} phải lớn hơn 0, tối đa " +
                    "99999999999.999 và tối đa 3 chữ số thập phân.",
                    new[] { field.Name });
            }
        }

        if (DeclaredValue is decimal declaredValue
            && (declaredValue < 0
                || declaredValue > 9999999999999999.99m
                || decimal.Round(declaredValue, 2) != declaredValue))
        {
            yield return new ValidationResult(
                "Giá trị khai báo phải từ 0 đến " +
                "9999999999999999.99 và tối đa 2 chữ số thập phân.",
                new[] { nameof(DeclaredValue) });
        }
    }
}
