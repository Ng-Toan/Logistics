using System.Text.RegularExpressions;

namespace Logistics.Contracts.Staff;

public static partial class StaffInputValidation
{
    public const int UsernameMinLength = 3;
    public const int UsernameMaxLength = 100;
    public const int TemporaryPasswordMinLength = 12;
    public const int TemporaryPasswordMaxLength = 128;
    public const int FullNameMaxLength = 200;
    public const int PhoneLength = 10;
    public const int EmailMaxLength = 254;
    public const int OptionalTextMaxLength = 150;

    [GeneratedRegex("^[A-Za-z0-9._-]{3,100}$", RegexOptions.CultureInvariant)]
    private static partial Regex UsernameRegex();

    [GeneratedRegex("^[0-9]+$", RegexOptions.CultureInvariant)]
    private static partial Regex DigitsOnlyRegex();

    public static string? ValidateUsername(string? raw, out string normalized)
    {
        normalized = raw?.Trim() ?? string.Empty;
        if (normalized.Length == 0)
            return "Vui lòng nhập tên đăng nhập.";
        if (normalized.Length is < UsernameMinLength or > UsernameMaxLength)
            return $"Tên đăng nhập cần từ {UsernameMinLength} đến {UsernameMaxLength} ký tự.";
        if (!UsernameRegex().IsMatch(normalized))
            return "Tên đăng nhập chỉ được gồm chữ không dấu, số và các ký tự . _ - (không khoảng trắng).";
        return null;
    }

    public static string? ValidateTemporaryPassword(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
            return "Vui lòng nhập mật khẩu tạm.";
        if (raw.Any(char.IsControl) || !string.Equals(raw, raw.Trim(), StringComparison.Ordinal))
            return "Mật khẩu tạm không được chứa ký tự điều khiển hoặc khoảng trắng ở đầu/cuối.";
        if (raw.Length is < TemporaryPasswordMinLength or > TemporaryPasswordMaxLength)
            return $"Mật khẩu tạm cần từ {TemporaryPasswordMinLength} đến {TemporaryPasswordMaxLength} ký tự.";
        return null;
    }

    public static string? ValidateFullName(string? raw, out string normalized)
    {
        normalized = raw?.Trim() ?? string.Empty;
        if (normalized.Length == 0)
            return "Vui lòng nhập họ tên nhân viên.";
        if (normalized.Length > FullNameMaxLength)
            return $"Họ tên không được vượt quá {FullNameMaxLength} ký tự.";
        if (normalized.Any(char.IsControl))
            return "Họ tên không được chứa ký tự điều khiển.";
        if (!normalized.Any(char.IsLetter))
            return "Họ tên phải chứa chữ cái, không chỉ gồm số hoặc ký tự đặc biệt.";
        return null;
    }

    public static string? ValidatePhone(string? raw, out string? normalized)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            normalized = null;
            return null;
        }
        var trimmed = raw.Trim();
        if (!DigitsOnlyRegex().IsMatch(trimmed))
        {
            normalized = null;
            return "Số điện thoại chỉ được nhập 10 chữ số, bắt đầu bằng 0 (không khoảng trắng hoặc ký tự khác).";
        }
        if (trimmed.Length != PhoneLength || trimmed[0] != '0')
        {
            normalized = null;
            return "Số điện thoại cần đúng 10 chữ số và bắt đầu bằng 0.";
        }
        normalized = trimmed;
        return null;
    }

    public static string? ValidateEmail(string? raw, out string? normalized)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            normalized = null;
            return null;
        }
        var trimmed = raw.Trim();
        if (trimmed.Length > EmailMaxLength)
        {
            normalized = null;
            return $"Email không được vượt quá {EmailMaxLength} ký tự.";
        }
        if (trimmed.Any(c => char.IsWhiteSpace(c) || char.IsControl(c)))
        {
            normalized = null;
            return "Email không được chứa khoảng trắng hoặc ký tự điều khiển.";
        }
        if (!IsValidStrictEmail(trimmed))
        {
            normalized = null;
            return "Email không đúng định dạng (ví dụ: ten@congty.vn).";
        }
        normalized = trimmed;
        return null;
    }

    public static string? ValidateOptionalText(string? raw, string label, out string? normalized, int maxLength = OptionalTextMaxLength)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            normalized = null;
            return null;
        }
        var trimmed = raw.Trim();
        if (trimmed.Any(char.IsControl))
        {
            normalized = null;
            return $"{label} không được chứa ký tự điều khiển.";
        }
        if (trimmed.Length > maxLength)
        {
            normalized = null;
            return $"{label} không được vượt quá {maxLength} ký tự.";
        }
        normalized = trimmed;
        return null;
    }

    public static StaffProfileValidationResult ValidateProfile(StaffProfileInput? input)
    {
        var errors = new Dictionary<string, string>(StringComparer.Ordinal);
        if (input is null)
        {
            errors[nameof(StaffProfileInput.FullName)] = "Thiếu hồ sơ nhân viên.";
            return new StaffProfileValidationResult(errors, null);
        }

        if (ValidateFullName(input.FullName, out var fullName) is { } nameError)
            errors[nameof(StaffProfileInput.FullName)] = nameError;
        if (ValidatePhone(input.Phone, out var phone) is { } phoneError)
            errors[nameof(StaffProfileInput.Phone)] = phoneError;
        if (ValidateEmail(input.Email, out var email) is { } emailError)
            errors[nameof(StaffProfileInput.Email)] = emailError;
        if (ValidateOptionalText(input.Department, "Bộ phận", out var department) is { } deptError)
            errors[nameof(StaffProfileInput.Department)] = deptError;
        if (ValidateOptionalText(input.JobTitle, "Chức danh", out var jobTitle) is { } titleError)
            errors[nameof(StaffProfileInput.JobTitle)] = titleError;

        var normalized = errors.Count == 0
            ? new StaffProfileInput(fullName, phone, email, department, jobTitle)
            : null;
        return new StaffProfileValidationResult(errors, normalized);
    }

    private static bool IsValidStrictEmail(string email)
    {
        var at = email.IndexOf('@');
        if (at <= 0 || at != email.LastIndexOf('@') || at == email.Length - 1)
            return false;

        var local = email[..at];
        var domain = email[(at + 1)..];
        if (local.Length is < 1 or > 64 || domain.Length is < 3 or > 253)
            return false;
        if (local[0] == '.' || local[^1] == '.' || local.Contains("..", StringComparison.Ordinal))
            return false;
        foreach (var ch in local)
        {
            if (!IsLocalChar(ch))
                return false;
        }

        if (domain[0] == '.' || domain[^1] == '.' || domain.Contains("..", StringComparison.Ordinal))
            return false;
        var labels = domain.Split('.');
        if (labels.Length < 2)
            return false;
        foreach (var label in labels)
        {
            if (label.Length is < 1 or > 63 || label[0] == '-' || label[^1] == '-')
                return false;
            foreach (var ch in label)
            {
                if (!(char.IsAsciiLetterOrDigit(ch) || ch == '-'))
                    return false;
            }
        }

        var tld = labels[^1];
        return tld.Length >= 2 && tld.All(char.IsAsciiLetter);
    }

    private static bool IsLocalChar(char ch) =>
        char.IsAsciiLetterOrDigit(ch) || ch is '.' or '_' or '-' or '+' or '!' or '#' or '$' or '%' or '&' or '\'' or '*' or '/' or '=' or '?' or '^' or '`' or '{' or '|' or '}' or '~';
}

public sealed record StaffProfileValidationResult(
    IReadOnlyDictionary<string, string> Errors,
    StaffProfileInput? NormalizedProfile)
{
    public bool IsValid => Errors.Count == 0 && NormalizedProfile is not null;
    public string? FirstError => Errors.Values.FirstOrDefault();
}
