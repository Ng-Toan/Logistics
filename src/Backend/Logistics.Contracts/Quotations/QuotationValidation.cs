using System.ComponentModel.DataAnnotations;
using System.Text.RegularExpressions;

namespace Logistics.Contracts.Quotations;

public static class QuotationValidation
{
    public const string PhoneMessage = "Số điện thoại phải gồm đúng 10 chữ số và bắt đầu bằng 0.";
    public static string? PhoneError(string? phone, bool required)
    {
        var text = phone?.Trim();
        if (string.IsNullOrEmpty(text)) return required ? PhoneMessage : null;
        return Regex.IsMatch(text, @"\A0[0-9]{9}\z") ? null : PhoneMessage;
    }

    public static IEnumerable<ValidationResult> DecimalErrors(decimal? value, string member, int precision, int scale, bool nonNegative)
    {
        if (!value.HasValue) yield break;
        var limit = precision == 14 ? 99999999999.999m : 9999999999999999.99m;
        if (value < -limit || value > limit || (nonNegative && value < 0) || decimal.Round(value.Value, scale) != value)
            yield return new ValidationResult($"{member}: vượt giới hạn numeric({precision},{scale}) hoặc giá trị không hợp lệ.", [member]);
    }
}
