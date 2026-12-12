using System.ComponentModel.DataAnnotations;
using System.Text.RegularExpressions;
using Logistics.Contracts.TransportRequests;
namespace Logistics.Contracts.Customers;

public static class CustomerValidation
{
    public const string NameRequirement = "Tên khách hàng cần từ 2 đến 200 ký tự và có ít nhất 1 chữ cái.";
    public static string? NameError(string? value)
    {
        var name = value?.Trim() ?? "";
        if (name.Length == 0) return "Vui lòng nhập tên khách hàng.";
        return name.Length is >= 2 and <= 200 && name.Any(char.IsLetter) ? null : NameRequirement;
    }
    public static string? EmailError(string? value)
    {
        var email = value?.Trim() ?? "";
        if (email.Length == 0) return "Vui lòng nhập email khách hàng.";
        if (email.Length > 255) return "Email khách hàng không được vượt quá 255 ký tự.";
        if (!new EmailAddressAttribute().IsValid(email) || email.Any(char.IsWhiteSpace))
            return "Email không đúng định dạng. Ví dụ: tenban@gmail.com.";
        if (!email.EndsWith("@gmail.com", StringComparison.OrdinalIgnoreCase))
            return "Vui lòng nhập địa chỉ Gmail có đuôi @gmail.com.";
        // Validate Gmail address syntax only. Existence/ownership still requires the confirmation link.
        var localPart = email[..email.LastIndexOf('@')];
        return Regex.IsMatch(localPart, @"\A[A-Za-z0-9]+(?:\.[A-Za-z0-9]+)*(?:\+[A-Za-z0-9._+-]+)?\z") ? null
            : "Tên Gmail không đúng định dạng. Dùng chữ, số và dấu chấm; không đặt dấu chấm ở đầu, cuối hoặc liên tiếp.";
    }
    public static string NormalizePhone(string? phone) => VietnamContactPhone.Normalize(phone);
    public static string? PhoneError(string? phone) => string.IsNullOrWhiteSpace(phone)
        ? "Vui lòng nhập số điện thoại khách hàng."
        : Regex.IsMatch(NormalizePhone(phone), @"\A0[35789][0-9]{8}\z") ? null
            : "Nhập số di động Việt Nam đầu 03, 05, 07, 08 hoặc 09 (10 số), hoặc +84 thay cho số 0 đầu.";
    public static string? TaxCodeError(string type, string? value) => type switch
    {
        "BUSINESS" when !IsBusinessTaxCode(value?.Trim()) => "Khách hàng doanh nghiệp cần mã số thuế gồm 10 hoặc 13 chữ số.",
        "INDIVIDUAL" when !string.IsNullOrWhiteSpace(value) => "Khách hàng cá nhân không có mã số thuế trong mô hình hiện tại.",
        _ => null
    };
    public static ValidationResult? ValidateName(string? value, ValidationContext context) => Result(NameError(value), context);
    public static ValidationResult? ValidateEmail(string? value, ValidationContext context) => Result(EmailError(value), context);
    public static ValidationResult? ValidatePhone(string? value, ValidationContext context) => Result(PhoneError(value), context);
    private static ValidationResult? Result(string? error, ValidationContext context) => error == null ? ValidationResult.Success
        : new ValidationResult(error, context.MemberName == null ? [] : [context.MemberName]);
    public static bool PhoneChanged(string? stored, string? submitted) => !string.Equals(stored, submitted, StringComparison.Ordinal);
    public static bool IsBusinessTaxCode(string? value) => value is not null
        && Regex.IsMatch(value, @"\A[0-9]{10}([0-9]{3})?\z");
}
