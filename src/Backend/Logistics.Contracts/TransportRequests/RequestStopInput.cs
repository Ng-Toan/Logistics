using System.ComponentModel.DataAnnotations;

namespace Logistics.Contracts.TransportRequests;

public sealed class RequestStopInput : IValidatableObject
{
    public string? LocationConfirmationToken { get; init; }
    // Khóa của điểm trong form, để lô hàng tham chiếu
    // trước khi điểm được cấp ID trong database.
    public Guid ClientKey { get; init; }

    // Null khi thêm điểm mới; có giá trị khi sửa điểm đã lưu.
    [Range(typeof(long), "1", "9223372036854775807")]
    public long? Id { get; init; }

    [Required(ErrorMessage = "Vui lòng chọn loại điểm.")]
    [RegularExpression(
        "^(PICKUP|DELIVERY)$",
        ErrorMessage = "Loại điểm phải là PICKUP hoặc DELIVERY.")]
    public string StopType { get; init => field = value?.Trim() ?? string.Empty; } = string.Empty;

    [Range(
        1,
        int.MaxValue,
        ErrorMessage = "Thứ tự điểm phải lớn hơn 0.")]
    public int SequenceNumber { get; init; }

    [Required(ErrorMessage = "Vui lòng nhập người liên hệ.")]
    [StringLength(
        150,
        ErrorMessage = "Tên người liên hệ tối đa 150 ký tự.")]
    public string ContactName { get; init => field = value?.Trim() ?? string.Empty; } = string.Empty;

    [Required(ErrorMessage = "Vui lòng nhập số điện thoại.")]
    [RegularExpression(
        @"^\+?[0-9]{9,15}$",
        ErrorMessage = "Số điện thoại cần 9–15 chữ số, có thể bắt đầu bằng +.")]
    public string ContactPhone { get; init => field = value?.Trim() ?? string.Empty; } = string.Empty;

    [Required(ErrorMessage = "Vui lòng nhập địa chỉ.")]
    public string Address { get; init => field = value?.Trim() ?? string.Empty; } = string.Empty;

    [Required(ErrorMessage = "Điểm chưa có vĩ độ.")]
    [Range(
        typeof(decimal),
        "-90",
        "90",
        ErrorMessage = "Vĩ độ phải nằm trong khoảng -90 đến 90.")]
    [System.Text.Json.Serialization.JsonConverter(typeof(SixDecimalJsonConverter))]
    public decimal? Latitude { get; init; }

    [Required(ErrorMessage = "Điểm chưa có kinh độ.")]
    [Range(
        typeof(decimal),
        "-180",
        "180",
        ErrorMessage = "Kinh độ phải nằm trong khoảng -180 đến 180.")]
    [System.Text.Json.Serialization.JsonConverter(typeof(SixDecimalJsonConverter))]
    public decimal? Longitude { get; init; }

    public DateTimeOffset? WindowStartAt { get; init; }

    public DateTimeOffset? WindowEndAt { get; init; }

    public string? Note { get; init; }

    public IEnumerable<ValidationResult> Validate(
        ValidationContext validationContext)
    {
        if (ClientKey == Guid.Empty)
        {
            yield return new ValidationResult(
                "Điểm phải có khóa nhận diện trong form.",
                new[] { nameof(ClientKey) });
        }

        if (!string.IsNullOrWhiteSpace(Address)
            && Address.Trim().Length < 5)
        {
            yield return new ValidationResult(
                "Địa chỉ phải có ít nhất 5 ký tự sau khi bỏ khoảng trắng.",
                new[] { nameof(Address) });
        }

        if (WindowStartAt.HasValue != WindowEndAt.HasValue)
        {
            yield return new ValidationResult(
                "Khung giờ cần có cả giờ bắt đầu và giờ kết thúc.",
                new[] { nameof(WindowStartAt), nameof(WindowEndAt) });
        }
        else if (WindowStartAt.HasValue
                 && WindowEndAt.HasValue
                 && WindowEndAt.Value <= WindowStartAt.Value)
        {
            yield return new ValidationResult(
                "Giờ kết thúc phải sau giờ bắt đầu.",
                new[] { nameof(WindowEndAt) });
        }
    }
}
