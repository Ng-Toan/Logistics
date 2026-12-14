using System.ComponentModel.DataAnnotations;
using System.Globalization;

namespace Logistics.Contracts.TransportRequests;

[AttributeUsage(AttributeTargets.Property)]
public sealed class RequestNameAttribute(bool contact = false) : ValidationAttribute
{
    public static string? Error(string? value, bool contact)
    {
        var text = value?.Trim() ?? "";
        if (text.Length == 0) return contact ? "Vui lòng nhập người liên hệ." : "Vui lòng nhập tên hàng.";
        return new StringInfo(text).LengthInTextElements < 2 || !text.Any(char.IsLetter)
            ? contact ? "Người liên hệ phải có ít nhất 2 ký tự và chứa chữ cái." : "Tên hàng phải có ít nhất 2 ký tự và chứa chữ cái."
            : null;
    }
    protected override ValidationResult? IsValid(object? value, ValidationContext context)
        => Error(value as string, contact) is { } error ? new(error, [context.MemberName!]) : ValidationResult.Success;
}
