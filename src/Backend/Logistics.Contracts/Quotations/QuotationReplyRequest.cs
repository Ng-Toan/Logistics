using System.ComponentModel.DataAnnotations;
using System.Text.Json.Serialization;
namespace Logistics.Contracts.Quotations;

// Public input; persistence adapter must enforce expiry/supersede/token rules atomically.
// Recipient email, quotation identity and token metadata must come from server verification.
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed class QuotationReplyRequest : IValidatableObject
{
    [Required, RegularExpression(@"\A(ACCEPTED|REJECTED|REVISION_REQUESTED)\z")]
    public string Decision { get; init => field = value?.Trim() ?? ""; } = "";
    public string? Comment { get; init => field = string.IsNullOrWhiteSpace(value) ? null : value.Trim(); }
    public IEnumerable<ValidationResult> Validate(ValidationContext validationContext)
    {
        if (Decision is "REJECTED" or "REVISION_REQUESTED" && Comment is null)
            yield return new("Cần nhập lý do từ chối hoặc yêu cầu chỉnh sửa.", [nameof(Comment)]);
    }
}
