using System.ComponentModel.DataAnnotations;

namespace Logistics.Contracts.Customers;

public sealed class CustomerEmailVerificationDecisionRequest
{
    [Required]
    [StringLength(43, MinimumLength = 43)]
    [RegularExpression(
        @"^[A-Za-z0-9_-]{43}$",
        ErrorMessage = "Token xác minh không hợp lệ.")]
    public string Token { get; init; } = string.Empty;

    [Required]
    [RegularExpression(
        "^(ACCEPT|REJECT)$",
        ErrorMessage = "Lựa chọn phải là ACCEPT hoặc REJECT.")]
    public string Decision { get; init; } = string.Empty;
}