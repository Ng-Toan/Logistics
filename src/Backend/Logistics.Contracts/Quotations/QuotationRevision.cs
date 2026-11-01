using System.ComponentModel.DataAnnotations;

namespace Logistics.Contracts.Quotations;

public sealed record QuotationRevisionContext(long QuotationId, long RowVersion, bool CanRevise,
    long? PendingContractId, long? ContractRowVersion, string Notice);

public sealed class CreateQuotationRevisionRequest : QuotationDraftInput
{
    [Required, Range(typeof(long), "0", "9223372036854775807")]
    public long? SourceRowVersion { get; init; }
    [Range(typeof(long), "1", "9223372036854775807")]
    public long? PendingContractId { get; init; }
    [Range(typeof(long), "0", "9223372036854775807")]
    public long? ContractRowVersion { get; init; }
    public override IEnumerable<ValidationResult> Validate(ValidationContext context)
    {
        foreach (var error in base.Validate(context)) yield return error;
        if (Items?.Any(i => i?.Id.HasValue == true) == true)
            yield return new("Bản chỉnh sửa không dùng lại ID dòng cũ.", [nameof(Items)]);
        if (PendingContractId.HasValue != ContractRowVersion.HasValue)
            yield return new("Thiếu định danh/phiên bản hợp đồng chờ ký.", [nameof(PendingContractId)]);
    }
}
