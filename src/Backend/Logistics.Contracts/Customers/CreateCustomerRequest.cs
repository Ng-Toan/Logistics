using System.ComponentModel.DataAnnotations;

namespace Logistics.Contracts.Customers;

public sealed class CreateCustomerRequest : IValidatableObject
{
    [Required(ErrorMessage = "Vui lòng nhập tên khách hàng.")]
    [StringLength(200, MinimumLength = 2, ErrorMessage = CustomerValidation.NameRequirement)]
    [CustomValidation(typeof(CustomerValidation), nameof(CustomerValidation.ValidateName))]
    public string CustomerName { get; init; } = string.Empty;

    [Required]
    [RegularExpression(
        "^(INDIVIDUAL|BUSINESS)$",
        ErrorMessage = "Loại khách hàng phải là INDIVIDUAL hoặc BUSINESS.")]
    public string CustomerType { get; init; } = string.Empty;

    [StringLength(13, ErrorMessage = "Mã số thuế không được vượt quá 13 chữ số.")]
    public string? TaxCode { get; init; }

    [CustomValidation(typeof(CustomerValidation), nameof(CustomerValidation.ValidatePhone))]
    public string? Phone { get; init; } = string.Empty;

    [Required(ErrorMessage = "Vui lòng nhập email khách hàng.")]
    [EmailAddress(ErrorMessage = "Email không đúng định dạng. Ví dụ: tenban@gmail.com.")]
    [StringLength(255, ErrorMessage = "Email khách hàng không được vượt quá 255 ký tự.")]
    [CustomValidation(typeof(CustomerValidation), nameof(CustomerValidation.ValidateEmail))]
    public string Email { get; init; } = string.Empty;

    public IEnumerable<ValidationResult> Validate(
        ValidationContext validationContext)
    {
        foreach (var result in ValidateProfile()) yield return result;
    }
    internal IEnumerable<ValidationResult> ValidateProfile()
    {
        if (string.IsNullOrWhiteSpace(CustomerName)
            || CustomerName.Trim().Length < 2)
        {
            yield return new ValidationResult(
                CustomerValidation.NameRequirement,
                new[] { nameof(CustomerName) });
        }

        if (CustomerType == "BUSINESS"
            && !CustomerValidation.IsBusinessTaxCode(TaxCode))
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
