using System.ComponentModel.DataAnnotations;
using System.Text;

namespace Logistics.Contracts.Schedules;

public static class ScheduleTextValidation
{
    public static string? ReasonError(string? input, bool required = false) => TextError(input, "Lý do", required);
    public static string? HolidayNameError(string? input) => TextError(input, "Tên ngày lễ / lý do nghỉ", true);

    private static string? TextError(string? input, string label, bool required)
    {
        var text = input?.Trim() ?? "";
        if (text.Length == 0) return required ? $"Vui lòng nhập {label.ToLowerInvariant()}." : null;
        if (text.Length > 500) return $"{label} tối đa 500 ký tự.";
        if (text.Any(c => char.IsControl(c) && c is not ('\r' or '\n' or '\t')))
            return $"{label} chứa ký tự không hợp lệ.";
        return text.EnumerateRunes().Any(Rune.IsLetter) ? null
            : $"{label} phải có chữ cái, không được chỉ nhập số hoặc ký hiệu.";
    }

    public static IEnumerable<ValidationResult> ReasonResults(string? reason)
    {
        if (ReasonError(reason) is {} message) yield return new ValidationResult(message, ["Reason"]);
    }
}
