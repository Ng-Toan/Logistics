using Logistics.Contracts.Quotations;
namespace Logistics.Contracts.Customers;

public static class CustomerValidation
{
    public static string? PhoneError(string? phone) => string.IsNullOrWhiteSpace(phone)
        ? "Vui lòng nhập số điện thoại khách hàng." : QuotationValidation.PhoneError(phone, true);
    public static bool PhoneChanged(string? stored, string? submitted) => !string.Equals(stored, submitted, StringComparison.Ordinal);
    public static bool IsBusinessTaxCode(string? value) => value is not null
        && System.Text.RegularExpressions.Regex.IsMatch(value, @"^[0-9]{10}([0-9]{3})?$");
}
