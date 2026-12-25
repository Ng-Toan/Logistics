using System.ComponentModel.DataAnnotations;
using Logistics.Contracts.Authentication;

namespace Logistics.Driver.Web.Models;

public sealed class DriverLoginForm
{
    [Required(ErrorMessage = "Nhập tên đăng nhập.")]
    public string Username { get; set; } = string.Empty;

    [Required(ErrorMessage = "Nhập mật khẩu.")]
    public string Password { get; set; } = string.Empty;
}

public sealed class TemporaryPasswordForm : IValidatableObject
{
    [Required(ErrorMessage = "Nhập mật khẩu tạm.")]
    public string CurrentPassword { get; set; } = string.Empty;

    [Required(ErrorMessage = "Nhập mật khẩu mới.")]
    public string NewPassword { get; set; } = string.Empty;

    [Required(ErrorMessage = "Xác nhận mật khẩu mới.")]
    public string ConfirmNewPassword { get; set; } = string.Empty;

    public IEnumerable<ValidationResult> Validate(ValidationContext validationContext)
    {
        if (!string.IsNullOrEmpty(NewPassword) && !DriverPasswordPolicy.IsValid(NewPassword))
            yield return new ValidationResult(DriverPasswordPolicy.ErrorMessage, [nameof(NewPassword)]);
    }
}

public sealed class ChangeOwnPasswordForm : IValidatableObject
{
    [Required(ErrorMessage = "Nhập mật khẩu hiện tại.")]
    public string CurrentPassword { get; set; } = string.Empty;

    [Required(ErrorMessage = "Nhập mật khẩu mới.")]
    public string NewPassword { get; set; } = string.Empty;

    [Required(ErrorMessage = "Xác nhận mật khẩu mới.")]
    public string ConfirmNewPassword { get; set; } = string.Empty;

    public IEnumerable<ValidationResult> Validate(ValidationContext validationContext)
    {
        if (!string.IsNullOrEmpty(NewPassword) && !DriverPasswordPolicy.IsValid(NewPassword))
        {
            yield return new ValidationResult(DriverPasswordPolicy.ErrorMessage, [nameof(NewPassword)]);
        }
    }
}
