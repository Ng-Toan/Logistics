using System.ComponentModel.DataAnnotations;
using Logistics.Contracts.TransportRequests;

namespace Logistics.Contracts.RegularCustomers;

public sealed record SavedAddressResponse(
    long Id,
    long CustomerId,
    string Label,
    string Address,
    decimal Latitude,
    decimal Longitude,
    DateTimeOffset LocationConfirmedAt,
    string ContactName,
    string ContactPhone,
    string DefaultHandlingProvider,
    string? Note,
    bool IsActive,
    long RowVersion,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt,
    string? DefaultStopType = null);

public sealed class UpsertSavedAddressRequest : IValidatableObject
{
    public Guid ClientKey { get; init; }

    [Required(ErrorMessage = "Vui lòng nhập nhãn địa chỉ.")]
    [StringLength(100, MinimumLength = 2, ErrorMessage = "Nhãn địa chỉ phải từ 2 đến 100 ký tự.")]
    public string Label { get; init => field = value?.Trim() ?? string.Empty; } = string.Empty;

    [Required(ErrorMessage = "Vui lòng nhập địa chỉ.")]
    [StringLength(500, MinimumLength = 5, ErrorMessage = "Địa chỉ phải từ 5 đến 500 ký tự.")]
    public string Address { get; init => field = value?.Trim() ?? string.Empty; } = string.Empty;

    [Required(ErrorMessage = "Vui lòng chọn vĩ độ trên bản đồ.")]
    [Range(typeof(decimal), "-90", "90", ErrorMessage = "Vĩ độ phải nằm trong khoảng -90 đến 90.")]
    [System.Text.Json.Serialization.JsonConverter(typeof(SixDecimalJsonConverter))]
    public decimal? Latitude { get; init; }

    [Required(ErrorMessage = "Vui lòng chọn kinh độ trên bản đồ.")]
    [Range(typeof(decimal), "-180", "180", ErrorMessage = "Kinh độ phải nằm trong khoảng -180 đến 180.")]
    [System.Text.Json.Serialization.JsonConverter(typeof(SixDecimalJsonConverter))]
    public decimal? Longitude { get; init; }

    [Required(ErrorMessage = "Địa chỉ phải được xác nhận trên bản đồ.")]
    public string LocationConfirmationToken { get; init; } = string.Empty;

    [Required(ErrorMessage = "Vui lòng nhập người liên hệ mặc định.")]
    [StringLength(150, MinimumLength = 2, ErrorMessage = "Tên người liên hệ phải từ 2 đến 150 ký tự.")]
    [RequestName(true)]
    public string DefaultContactName { get; init => field = value?.Trim() ?? string.Empty; } = string.Empty;

    [Required(ErrorMessage = "Vui lòng nhập số điện thoại mặc định.")]
    [VietnamContactPhone]
    public string DefaultContactPhone { get; init => field = VietnamContactPhone.Normalize(value?.Trim()); } = string.Empty;

    [Required(ErrorMessage = "Vui lòng chọn bên bốc/dỡ mặc định.")]
    [RegularExpression("^(CUSTOMER|COMPANY)$", ErrorMessage = "Bên bốc/dỡ phải là CUSTOMER hoặc COMPANY.")]
    public string DefaultHandlingProvider { get; init => field = value?.Trim().ToUpperInvariant() ?? string.Empty; } = string.Empty;

    [StringLength(1000, ErrorMessage = "Ghi chú tối đa 1000 ký tự.")]
    public string? Note { get; init; }

    [RegularExpression("^(PICKUP|DELIVERY)$", ErrorMessage = "Loại điểm mặc định phải là PICKUP hoặc DELIVERY.")]
    public string? DefaultStopType { get; init; }

    [Range(typeof(long), "0", "9223372036854775807")]
    public long? RowVersion { get; init; }

    public IEnumerable<ValidationResult> Validate(ValidationContext validationContext)
    {
        if (ClientKey == Guid.Empty)
        {
            yield return new ValidationResult("Thiếu khóa nhận diện bản đồ (ClientKey).", [nameof(ClientKey)]);
        }

        if (string.IsNullOrWhiteSpace(Label) || Label.Length < 2)
        {
            yield return new ValidationResult("Nhãn địa chỉ phải có ít nhất 2 ký tự.", [nameof(Label)]);
        }

        if (string.IsNullOrWhiteSpace(Address) || Address.Length < 5)
        {
            yield return new ValidationResult("Địa chỉ phải có ít nhất 5 ký tự.", [nameof(Address)]);
        }
    }
}

public sealed class SavedAddressLocationConfirmationRequest : IValidatableObject
{
    public Guid ClientKey { get; init; }

    public IEnumerable<ValidationResult> Validate(ValidationContext validationContext)
    {
        if (ClientKey == Guid.Empty)
        {
            yield return new ValidationResult("ClientKey không được để trống.", [nameof(ClientKey)]);
        }
    }
}
