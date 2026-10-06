using System.ComponentModel.DataAnnotations;

namespace Logistics.Contracts.Customers;

public sealed class UpdateCustomerRequest : IValidatableObject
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

    public bool? IsActive { get; init; }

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

        return customerData.Validate(validationContext);
    }
}