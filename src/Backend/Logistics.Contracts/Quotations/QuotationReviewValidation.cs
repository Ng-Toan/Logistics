using System.Text;

namespace Logistics.Contracts.Quotations;

public static class QuotationReviewValidation
{
    public static string? ReasonError(string? reason)
    {
        var text = reason?.Trim();
        if (string.IsNullOrEmpty(text)) return "Vui lòng nhập lý do trả lại.";
        if (text.Length > 4000) return "Lý do trả lại tối đa 4000 ký tự.";
        foreach (var rune in text.EnumerateRunes())
            if (Rune.IsLetter(rune)) return null;
        return "Lý do trả lại phải có ít nhất một chữ cái.";
    }
}
