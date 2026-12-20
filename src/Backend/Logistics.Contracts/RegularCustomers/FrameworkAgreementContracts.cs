using System.ComponentModel.DataAnnotations;

namespace Logistics.Contracts.RegularCustomers;

public sealed record FrameworkAgreementResponse(
    long Id,
    string AgreementNumber,
    long CustomerId,
    string CustomerCode,
    string CustomerName,
    string Status,
    string EffectiveStatus,
    bool IsCurrentlyValid,
    DateTimeOffset EffectiveFrom,
    DateTimeOffset EffectiveTo,
    long? DefaultVehicleTypeId,
    string? DefaultVehicleTypeName,
    string? TermsSummary,
    string? StatusReason,
    DateTimeOffset? ActivatedAt,
    long? ActivatedByAccountId,
    long RowVersion,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt);

public sealed class CreateFrameworkAgreementRequest : IValidatableObject
{
    [Required(ErrorMessage = "Vui lòng chọn khách hàng.")]
    [Range(typeof(long), "1", "9223372036854775807")]
    public long? CustomerId { get; init; }

    [Required(ErrorMessage = "Vui lòng chọn thời điểm bắt đầu hiệu lực.")]
    public DateTimeOffset? EffectiveFrom { get; init; }

    [Required(ErrorMessage = "Vui lòng chọn thời điểm kết thúc hiệu lực.")]
    public DateTimeOffset? EffectiveTo { get; init; }

    [Range(typeof(long), "1", "9223372036854775807")]
    public long? DefaultVehicleTypeId { get; init; }

    [StringLength(2000, ErrorMessage = "Tóm tắt điều khoản tối đa 2000 ký tự.")]
    public string? TermsSummary { get; init; }

    public IEnumerable<ValidationResult> Validate(ValidationContext validationContext)
    {
        if (EffectiveFrom.HasValue && EffectiveTo.HasValue && EffectiveTo.Value <= EffectiveFrom.Value)
        {
            yield return new ValidationResult(
                "Thời điểm kết thúc hiệu lực phải sau thời điểm bắt đầu.",
                [nameof(EffectiveTo)]);
        }
    }
}

public sealed class UpdateFrameworkAgreementRequest : IValidatableObject
{
    public DateTimeOffset? EffectiveFrom { get; init; }

    [Required(ErrorMessage = "Vui lòng chọn thời điểm kết thúc hiệu lực.")]
    public DateTimeOffset? EffectiveTo { get; init; }

    [Range(typeof(long), "1", "9223372036854775807")]
    public long? DefaultVehicleTypeId { get; init; }

    [StringLength(2000, ErrorMessage = "Tóm tắt điều khoản tối đa 2000 ký tự.")]
    public string? TermsSummary { get; init; }

    [Required(ErrorMessage = "Thiếu phiên bản hợp đồng nguyên tắc.")]
    [Range(typeof(long), "0", "9223372036854775807")]
    public long? RowVersion { get; init; }

    public IEnumerable<ValidationResult> Validate(ValidationContext validationContext)
    {
        if (EffectiveFrom.HasValue && EffectiveTo.HasValue && EffectiveTo.Value <= EffectiveFrom.Value)
        {
            yield return new ValidationResult(
                "Thời điểm kết thúc hiệu lực phải sau thời điểm bắt đầu.",
                [nameof(EffectiveTo)]);
        }
    }
}

public sealed class FrameworkAgreementActionRequest
{
    [Required(ErrorMessage = "Thiếu phiên bản hợp đồng nguyên tắc.")]
    [Range(typeof(long), "0", "9223372036854775807")]
    public long? RowVersion { get; init; }
}

public sealed class FrameworkAgreementReasonRequest : IValidatableObject
{
    [Required(ErrorMessage = "Vui lòng nhập lý do.")]
    [StringLength(500, MinimumLength = 3, ErrorMessage = "Lý do phải từ 3 đến 500 ký tự.")]
    public string Reason { get; init => field = value?.Trim() ?? string.Empty; } = string.Empty;

    [Required(ErrorMessage = "Thiếu phiên bản hợp đồng nguyên tắc.")]
    [Range(typeof(long), "0", "9223372036854775807")]
    public long? RowVersion { get; init; }

    public IEnumerable<ValidationResult> Validate(ValidationContext validationContext)
    {
        if (string.IsNullOrWhiteSpace(Reason) || Reason.Length < 3)
        {
            yield return new ValidationResult(
                "Lý do phải có ít nhất 3 ký tự sau khi bỏ khoảng trắng.",
                [nameof(Reason)]);
        }
    }
}
