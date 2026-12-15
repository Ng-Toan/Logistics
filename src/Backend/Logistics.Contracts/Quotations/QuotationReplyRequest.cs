using System.ComponentModel.DataAnnotations;
using System.Text.Json.Serialization;
using System.Text;
namespace Logistics.Contracts.Quotations;

// Public input; persistence adapter must enforce expiry/supersede/token rules atomically.
// Recipient email, quotation identity and token metadata must come from server verification.
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed class QuotationReplyRequest : IValidatableObject
{
    [Required(ErrorMessage = "Vui lòng chọn cách phản hồi.")]
    [RegularExpression(@"\A(ACCEPTED|REJECTED|REVISION_REQUESTED)\z", ErrorMessage = "Cách phản hồi không hợp lệ.")]
    public string Decision { get; init => field = value?.Trim() ?? ""; } = "";
    public string? Comment { get; init => field = string.IsNullOrWhiteSpace(value) ? null : value.Trim(); }
    public IEnumerable<ValidationResult> Validate(ValidationContext validationContext)
    {
        if (Decision == "ACCEPTED" && Comment is not null)
        {
            yield return new("Chấp nhận báo giá không kèm lý do. Hãy bỏ nội dung lý do hoặc chọn từ chối/yêu cầu chỉnh sửa.", [nameof(Comment)]);
            yield break;
        }
        if (Decision is "REJECTED" or "REVISION_REQUESTED" && Comment is null)
            yield return new("Cần nhập lý do từ chối hoặc yêu cầu chỉnh sửa.", [nameof(Comment)]);
        if (Comment is not null && !HasLetter(Comment))
            yield return new("Lý do phản hồi phải có ít nhất một chữ cái.", [nameof(Comment)]);
    }
    private static bool HasLetter(string text)
    {
        foreach (var rune in text.EnumerateRunes())
            if (Rune.IsLetter(rune)) return true;
        return false;
    }
}
