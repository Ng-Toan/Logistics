using System.ComponentModel.DataAnnotations;
using Logistics.Contracts.TransportRequests;

namespace Logistics.Contracts.RegularCustomers;

public sealed record OrderTemplateSummaryResponse(
    long Id,
    long CustomerId,
    string TemplateCode,
    string TemplateName,
    long? DefaultVehicleTypeId,
    string? DefaultVehicleTypeName,
    bool UseFrameworkAgreementByDefault,
    int StopCount,
    int LotCount,
    decimal TotalWeightKg,
    bool IsActive,
    long RowVersion,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt);

public sealed record OrderTemplateStopResponse(
    long Id,
    long? SavedAddressId,
    int SequenceNumber,
    string StopType,
    string Address,
    decimal Latitude,
    decimal Longitude,
    DateTimeOffset LocationConfirmedAt,
    string ContactName,
    string ContactPhone,
    string HandlingProvider,
    string? Note);

public sealed record OrderTemplateLotResponse(
    long Id,
    long PickupTemplateStopId,
    long DeliveryTemplateStopId,
    string CargoName,
    string Unit,
    decimal Quantity,
    decimal WeightKg,
    string? Note);

public sealed record OrderTemplateDetailResponse(
    OrderTemplateSummaryResponse Summary,
    string? Note,
    IReadOnlyList<OrderTemplateStopResponse> Stops,
    IReadOnlyList<OrderTemplateLotResponse> Lots);

public sealed class OrderTemplateStopInput : IValidatableObject
{
    public Guid ClientKey { get; init; }

    [Range(typeof(long), "1", "9223372036854775807")]
    public long? Id { get; init; }

    [Range(typeof(long), "1", "9223372036854775807")]
    public long? SavedAddressId { get; init; }

    [Range(1, int.MaxValue, ErrorMessage = "Thứ tự điểm phải lớn hơn 0.")]
    public int SequenceNumber { get; init; }

    [Required(ErrorMessage = "Vui lòng chọn loại điểm.")]
    [RegularExpression("^(PICKUP|DELIVERY)$", ErrorMessage = "Loại điểm phải là PICKUP hoặc DELIVERY.")]
    public string StopType { get; init => field = value?.Trim().ToUpperInvariant() ?? string.Empty; } = string.Empty;

    [StringLength(500, ErrorMessage = "Địa chỉ tối đa 500 ký tự.")]
    public string Address { get; init => field = value?.Trim() ?? string.Empty; } = string.Empty;

    [Range(typeof(decimal), "-90", "90", ErrorMessage = "Vĩ độ phải nằm trong khoảng -90 đến 90.")]
    [System.Text.Json.Serialization.JsonConverter(typeof(SixDecimalJsonConverter))]
    public decimal? Latitude { get; init; }

    [Range(typeof(decimal), "-180", "180", ErrorMessage = "Kinh độ phải nằm trong khoảng -180 đến 180.")]
    [System.Text.Json.Serialization.JsonConverter(typeof(SixDecimalJsonConverter))]
    public decimal? Longitude { get; init; }

    public string? LocationConfirmationToken { get; init; }

    [StringLength(150, ErrorMessage = "Tên người liên hệ tối đa 150 ký tự.")]
    public string ContactName { get; init => field = value?.Trim() ?? string.Empty; } = string.Empty;

    public string ContactPhone { get; init => field = VietnamContactPhone.Normalize(value?.Trim()); } = string.Empty;

    [RegularExpression("^(CUSTOMER|COMPANY)$", ErrorMessage = "Bên bốc/dỡ phải là CUSTOMER hoặc COMPANY.")]
    public string? HandlingProvider { get; init; }

    [StringLength(1000, ErrorMessage = "Ghi chú tối đa 1000 ký tự.")]
    public string? Note { get; init; }

    public IEnumerable<ValidationResult> Validate(ValidationContext validationContext)
    {
        if (ClientKey == Guid.Empty)
        {
            yield return new ValidationResult("Điểm mẫu phải có khóa nhận diện (ClientKey).", [nameof(ClientKey)]);
        }

        if (!SavedAddressId.HasValue)
        {
            if (string.IsNullOrWhiteSpace(Address) || Address.Length < 5)
            {
                yield return new ValidationResult("Địa chỉ phải có ít nhất 5 ký tự.", [nameof(Address)]);
            }

            if (!Latitude.HasValue || !Longitude.HasValue)
            {
                yield return new ValidationResult("Điểm không dùng sổ địa chỉ phải có vĩ độ và kinh độ.", [nameof(Latitude)]);
            }

            if (!Id.HasValue && string.IsNullOrWhiteSpace(LocationConfirmationToken))
            {
                yield return new ValidationResult("Điểm không dùng sổ địa chỉ phải có xác nhận bản đồ.", [nameof(LocationConfirmationToken)]);
            }

            if (string.IsNullOrWhiteSpace(ContactName) || ContactName.Length < 2)
            {
                yield return new ValidationResult("Vui lòng nhập người liên hệ (tối thiểu 2 ký tự).", [nameof(ContactName)]);
            }

            if (string.IsNullOrWhiteSpace(HandlingProvider))
            {
                yield return new ValidationResult("Vui lòng chọn bên bốc/dỡ.", [nameof(HandlingProvider)]);
            }
        }
    }
}

public sealed class OrderTemplateLotInput : IValidatableObject
{
    public Guid PickupStopKey { get; init; }

    public Guid DeliveryStopKey { get; init; }

    [Required(ErrorMessage = "Vui lòng nhập tên hàng.")]
    [StringLength(200, ErrorMessage = "Tên hàng tối đa 200 ký tự.")]
    [RequestName(false)]
    public string CargoName { get; init => field = value?.Trim() ?? string.Empty; } = string.Empty;

    [Required(ErrorMessage = "Vui lòng nhập đơn vị.")]
    [StringLength(30, ErrorMessage = "Đơn vị tối đa 30 ký tự.")]
    public string Unit { get; init => field = value?.Trim() ?? string.Empty; } = string.Empty;

    [Required(ErrorMessage = "Vui lòng nhập số lượng.")]
    [System.Text.Json.Serialization.JsonConverter(typeof(ThreeDecimalJsonConverter))]
    public decimal? Quantity { get; init; }

    [Required(ErrorMessage = "Vui lòng nhập khối lượng (kg).")]
    [System.Text.Json.Serialization.JsonConverter(typeof(ThreeDecimalJsonConverter))]
    public decimal? WeightKg { get; init; }

    [StringLength(1000, ErrorMessage = "Ghi chú tối đa 1000 ký tự.")]
    public string? Note { get; init; }

    public IEnumerable<ValidationResult> Validate(ValidationContext validationContext)
    {
        if (PickupStopKey == Guid.Empty || DeliveryStopKey == Guid.Empty)
        {
            yield return new ValidationResult("Vui lòng chọn điểm lấy và điểm giao.", [nameof(PickupStopKey)]);
        }
        else if (PickupStopKey == DeliveryStopKey)
        {
            yield return new ValidationResult("Điểm lấy và điểm giao phải khác nhau.", [nameof(PickupStopKey), nameof(DeliveryStopKey)]);
        }

        if (Quantity is decimal qty && (qty <= 0 || qty > 99999999999.999m || decimal.Round(qty, 3) != qty))
        {
            yield return new ValidationResult("Số lượng phải lớn hơn 0 và tối đa 3 chữ số thập phân.", [nameof(Quantity)]);
        }

        if (WeightKg is decimal weight && (weight <= 0 || weight > 99999999999.999m || decimal.Round(weight, 3) != weight))
        {
            yield return new ValidationResult("Khối lượng (kg) phải lớn hơn 0 và tối đa 3 chữ số thập phân.", [nameof(WeightKg)]);
        }
    }
}

public sealed class UpsertOrderTemplateRequest
{
    [Required(ErrorMessage = "Vui lòng nhập tên mẫu vận chuyển.")]
    [StringLength(150, MinimumLength = 2, ErrorMessage = "Tên mẫu phải từ 2 đến 150 ký tự.")]
    public string TemplateName { get; init => field = value?.Trim() ?? string.Empty; } = string.Empty;

    [Range(typeof(long), "1", "9223372036854775807")]
    public long? DefaultVehicleTypeId { get; init; }

    public bool UseFrameworkAgreementByDefault { get; init; } = true;

    [StringLength(2000, ErrorMessage = "Ghi chú tối đa 2000 ký tự.")]
    public string? Note { get; init; }

    [Range(typeof(long), "0", "9223372036854775807")]
    public long? RowVersion { get; init; }

    [Required(ErrorMessage = "Mẫu vận chuyển phải có danh sách điểm.")]
    [MinLength(2, ErrorMessage = "Mẫu vận chuyển phải có ít nhất 1 điểm lấy và 1 điểm giao.")]
    public IReadOnlyList<OrderTemplateStopInput> Stops { get; init; } = [];

    [Required(ErrorMessage = "Mẫu vận chuyển phải có danh sách lô hàng.")]
    [MinLength(1, ErrorMessage = "Mẫu vận chuyển phải có ít nhất 1 lô hàng.")]
    public IReadOnlyList<OrderTemplateLotInput> Lots { get; init; } = [];
}
