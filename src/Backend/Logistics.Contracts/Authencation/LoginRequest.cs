using System.ComponentModel.DataAnnotations;

namespace Logistics.Contracts.Authentication;

public sealed class LoginRequest
{
    [Required(ErrorMessage = "Tên đăng nhập là bắt buộc.")]
    [StringLength(
        100,
        MinimumLength = 3,
        ErrorMessage = "Tên đăng nhập phải từ 3 đến 100 ký tự.")]
    public string Username { get; init; } = string.Empty;

    [Required(ErrorMessage = "Mật khẩu là bắt buộc.")]
    [StringLength(
        200,
        MinimumLength = 8,
        ErrorMessage = "Mật khẩu phải có ít nhất 8 ký tự.")]
    public string Password { get; init; } = string.Empty;

    public string? DeviceName { get; init; }
}