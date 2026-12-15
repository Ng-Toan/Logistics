using System.ComponentModel.DataAnnotations;
using System.Text.Json.Serialization;
using Logistics.Contracts.TransportRequests;

namespace Logistics.Contracts.Quotations;

// Shared manual-quotation inputs for API validation and server-side calculation.
public abstract class QuotationDraftInput : IValidatableObject
{
    [Required, Range(typeof(long), "1", "9223372036854775807")]
    public long? RequestId { get; init; }
    [Range(typeof(long), "1", "9223372036854775807")]
    public long? PricingRuleId { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool UseRoutePricing { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    [StringLength(16384)] public string? RoutePricingReceipt { get; init; }
    public virtual DateTimeOffset? ValidUntil { get; init; }
    [Required, JsonConverter(typeof(TwoDecimalJsonConverter))]
    public decimal? DiscountAmount { get; init; } = 0m;
    [Required] public List<QuotationChargeInput> Items { get; init; } = [];

    public virtual IEnumerable<ValidationResult> Validate(ValidationContext context)
    {
        foreach (var error in QuotationValidation.DecimalErrors(DiscountAmount, nameof(DiscountAmount), 18, 2, true)) yield return error;
        if (DiscountAmount is not null && DiscountAmount != 0)
            yield return new("Đợt này không áp dụng chiết khấu.", [nameof(DiscountAmount)]);
        if (Items is null) yield break;
        if (Items.Any(i => i is null)) yield return new("Danh sách không được chứa dòng null.", [nameof(Items)]);
        else
        {
            if (Items.Select(i => i.ClientKey).Distinct().Count() != Items.Count)
                yield return new("Khóa dòng báo giá không được trùng.", [nameof(Items)]);
            if (Items.Select(i => i.SequenceNumber).Distinct().Count() != Items.Count)
                yield return new("Thứ tự dòng báo giá không được trùng.", [nameof(Items)]);
            var ids = Items.Where(i => i.Id.HasValue).Select(i => i.Id!.Value).ToArray();
            if (ids.Distinct().Count() != ids.Length) yield return new("ID dòng không được trùng.", [nameof(Items)]);
        }
    }
}

public sealed class CreateQuotationDraftRequest : QuotationDraftInput
{
    public override IEnumerable<ValidationResult> Validate(ValidationContext context)
    {
        foreach (var error in base.Validate(context)) yield return error;
        if (Items?.Any(i => i?.Id.HasValue == true) == true)
            yield return new("Tạo báo giá mới không nhận ID dòng đã lưu.", [nameof(Items)]);
    }
}

public sealed class UpdateQuotationDraftRequest : QuotationDraftInput
{
    [Required] public override DateTimeOffset? ValidUntil { get; init; }
    [Required, Range(typeof(long), "0", "9223372036854775807")]
    public long? RowVersion { get; init; }
}

public sealed class QuotationVersionRequest
{
    [Required, Range(typeof(long), "0", "9223372036854775807")]
    public long? RowVersion { get; init; }
}
