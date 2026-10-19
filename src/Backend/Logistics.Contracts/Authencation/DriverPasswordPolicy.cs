namespace Logistics.Contracts.Authentication;

public static class DriverPasswordPolicy
{
    public const string ErrorMessage = "Mật khẩu mới cần từ 8 đến 200 ký tự, có chữ hoa, chữ thường, chữ số và ký tự đặc biệt.";

    public static bool IsValid(string? password) =>
        password is { Length: >= 8 and <= 200 }
        && password.Any(char.IsUpper)
        && password.Any(char.IsLower)
        && password.Any(char.IsDigit)
        && password.Any(character => char.IsPunctuation(character) || char.IsSymbol(character));
}
