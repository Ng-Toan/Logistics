using System.ComponentModel.DataAnnotations;
using System.Text.Json.Serialization;
using Logistics.Contracts.TransportRequests;

namespace Logistics.Contracts.Quotations;

public sealed class QuotationChargeInput : IValidatableObject
{
    public Guid ClientKey { get; init; }
    [Range(typeof(long), "1", "9223372036854775807")] public long? Id { get; init; }
    [Required, RegularExpression("^(WEIGHT|MINIMUM|OUTSIDE_AREA|EXTRA_STOP|SPECIAL_HANDLING|DISCOUNT|ADJUSTMENT|TRIP_FARE)$")]
    public string ChargeType { get; init => field = value?.Trim() ?? ""; } = "";
    [Required(ErrorMessage = "Vui lòng nhập mô tả khoản phí.")]
    [StringLength(250, ErrorMessage = "Mô tả khoản phí tối đa 250 ký tự.")]
    [RegularExpression(@"[\s\S]*\p{L}[\s\S]*", ErrorMessage = "Mô tả khoản phí phải có ít nhất một chữ cái.")]
    public string Description { get; init => field = value?.Trim() ?? ""; } = "";
    [Required, JsonConverter(typeof(ThreeDecimalJsonConverter))] public decimal? Quantity { get; init; }
    [Required, JsonConverter(typeof(WholeVndJsonConverter))] public decimal? UnitPrice { get; init; }
    [Range(1, int.MaxValue)] public int SequenceNumber { get; init; }

    public IEnumerable<ValidationResult> Validate(ValidationContext context)
    {
        if (ChargeType == "DISCOUNT")
            yield return new("Đợt này không áp dụng dòng chiết khấu.", [nameof(ChargeType)]);
        if (ClientKey == Guid.Empty) yield return new("Thiếu khóa dòng báo giá.", [nameof(ClientKey)]);
        foreach (var error in QuotationValidation.DecimalErrors(Quantity, nameof(Quantity), 14, 3, true)) yield return error;
        if (Quantity == 0) yield return new("Số lượng phải lớn hơn 0.", [nameof(Quantity)]);
        foreach (var error in QuotationValidation.DecimalErrors(UnitPrice, nameof(UnitPrice), 18, 2, true)) yield return error;
        if (UnitPrice.HasValue && !QuotationMoney.IsWholeVnd(UnitPrice.Value))
            yield return new("Đơn giá phải là số nguyên VND không âm, trong giới hạn lưu trữ.", [nameof(UnitPrice)]);
    }
}

// Scoped to quotations; leave LOG-21's shared decimal converters unchanged.
public sealed class WholeVndJsonConverter() : ExactDecimalJsonConverter(0);
