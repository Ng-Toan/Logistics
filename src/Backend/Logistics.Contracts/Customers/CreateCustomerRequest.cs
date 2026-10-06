using System.ComponentModel.DataAnnotations;

namespace Logistics.Contracts.Customers;

public sealed class CreateCustomerRequest : IValidatableObject
{
    [Required]
    [StringLength(200, MinimumLength = 2)]
    public string CustomerName { get; init; } = string.Empty;

    [Required]
    [RegularExpression(
        "^(INDIVIDUAL|BUSINESS)$",
        ErrorMessage = "Loại khách hàng phải là INDIVIDUAL hoặc BUSINESS.")]
    public string CustomerType { get; init; } = string.Empty;

    [StringLength(13)]
    public string? TaxCode { get; init; }

    [Required]
    [RegularExpression(
        @"^\+?[0-9]{9,15}$",
        ErrorMessage = "Số điện thoại phải có 9–15 chữ số, có thể bắt đầu bằng +.")]
    public string Phone { get; init; } = string.Empty;

    [Required]
    [EmailAddress]
    [StringLength(255)]
    public string Email { get; init; } = string.Empty;

    public IEnumerable<ValidationResult> Validate(
        ValidationContext validationContext)
    {
        if (string.IsNullOrWhiteSpace(CustomerName)
            || CustomerName.Trim().Length < 2)
        {
            yield return new ValidationResult(
                "Tên khách hàng phải có ít nhất 2 ký tự sau khi bỏ khoảng trắng.",
                new[] { nameof(CustomerName) });
        }

        if (CustomerType == "BUSINESS"
            && (TaxCode is null
                || !System.Text.RegularExpressions.Regex.IsMatch(
                    TaxCode, @"^[0-9]{10}([0-9]{3})?$")))
        {
            yield return new ValidationResult(
                "Khách hàng doanh nghiệp cần mã số thuế gồm 10 hoặc 13 chữ số.",
                new[] { nameof(TaxCode) });
        }

        if (CustomerType == "INDIVIDUAL"
            && !string.IsNullOrEmpty(TaxCode))
        {
            yield return new ValidationResult(
                "Khách hàng cá nhân không có mã số thuế trong mô hình hiện tại.",
                new[] { nameof(TaxCode) });
        }
    }
}