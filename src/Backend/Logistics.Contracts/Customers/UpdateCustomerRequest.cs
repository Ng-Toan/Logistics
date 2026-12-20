using System.ComponentModel.DataAnnotations;

namespace Logistics.Contracts.Customers;

public sealed class UpdateCustomerRequest : IValidatableObject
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

    public string? Phone { get; init; } = string.Empty;

    [Required(ErrorMessage = "Vui lòng nhập email khách hàng.")]
    [EmailAddress(ErrorMessage = "Email không đúng định dạng. Ví dụ: tenban@gmail.com.")]
    [StringLength(255, ErrorMessage = "Email khách hàng không được vượt quá 255 ký tự.")]
    [CustomValidation(typeof(CustomerValidation), nameof(CustomerValidation.ValidateEmail))]
    public string Email { get; init; } = string.Empty;

    public bool? IsActive { get; init; }

    public bool? IsRegular { get; init; }

    [Required]
    [Range(typeof(long), "0", "9223372036854775807")]
    public long? RowVersion { get; init; }

    public IEnumerable<ValidationResult> Validate(
        ValidationContext validationContext)
    {
        var customerData = new CreateCustomerRequest
        {
            CustomerName = CustomerName,
            CustomerType = CustomerType,
            TaxCode = TaxCode,
            Phone = Phone,
            Email = Email
        };

        // Format is checked against the locked stored value by CustomerService.
        return customerData.ValidateProfile();
    }
}
