using System.ComponentModel.DataAnnotations;
using Logistics.Contracts.Contracts;

namespace Logistics.Contracts.Settings;

public static class SystemSettingsValidation
{
    public const int MaxLogoBytes = 512 * 1024;
    public static SystemSettingsData Normalize(SystemSettingsData v) => v with {
        CompanyName = v.CompanyName?.Trim() ?? "", CompanyAddress = v.CompanyAddress?.Trim() ?? "",
        CompanyTaxCode = ContractTermsValidation.NormalizeTaxCode(v.CompanyTaxCode),
        CompanyPhone = ContractTermsValidation.NormalizePhone(v.CompanyPhone), CompanyEmail = v.CompanyEmail?.Trim() ?? "",
        IssuerRepresentative = v.IssuerRepresentative?.Trim() ?? "", IssuerTitle = v.IssuerTitle?.Trim() ?? "",
        DefaultLegalTerms = v.DefaultLegalTerms?.Trim() ?? "", DefaultQuotationNote = v.DefaultQuotationNote?.Trim() ?? ""
    };

    public static IReadOnlyDictionary<string, string[]> Validate(SystemSettingsData? raw, bool allowLegacyShortEmail = false)
    {
        Dictionary<string, string[]> errors = [];
        if (raw is null) { errors["Values"] = ["Thiếu dữ liệu cấu hình."]; return errors; }
        var v = Normalize(raw);
        void Text(string key, string value, int min, int max, bool required = false, bool letters = true) {
            if (value.Length == 0 && !required) return;
            if (value.Length < min || value.Length > max || value.Any(c => char.IsControl(c) && c is not ('\r' or '\n' or '\t'))
                || letters && !value.EnumerateRunes().Any(System.Text.Rune.IsLetter))
                errors[key] = [$"Cần từ {min} đến {max} ký tự" + (letters ? " và có ít nhất một chữ cái." : ".")];
        }
        void Range(string key, int value, int min, int max) { if (value < min || value > max) errors[key] = [$"Giá trị phải từ {min} đến {max}."]; }
        Text(nameof(v.CompanyName), v.CompanyName, 2, 250, true);
        Text(nameof(v.CompanyAddress), v.CompanyAddress, 5, 1000, true);
        Text(nameof(v.IssuerRepresentative), v.IssuerRepresentative, 2, 250);
        Text(nameof(v.IssuerTitle), v.IssuerTitle, 2, 150);
        Text(nameof(v.DefaultLegalTerms), v.DefaultLegalTerms, 20, 20000);
        Text(nameof(v.DefaultQuotationNote), v.DefaultQuotationNote, 0, 1000, letters:false);
        if (v.CompanyTaxCode.Length > 0 && !System.Text.RegularExpressions.Regex.IsMatch(v.CompanyTaxCode, @"\A[0-9]{10}([0-9]{3})?\z"))
            errors[nameof(v.CompanyTaxCode)] = ["Mã số thuế cần 10 hoặc 13 số; chấp nhận dạng 10 số-3 số."];
        if (ContractTermsValidation.PhoneError(v.CompanyPhone) is {} phone) errors[nameof(v.CompanyPhone)] = [phone];
        if (v.CompanyEmail.Length > 255 || v.CompanyEmail.Length > 0 && !new EmailAddressAttribute().IsValid(v.CompanyEmail))
            errors[nameof(v.CompanyEmail)] = ["Email không hợp lệ hoặc vượt quá 255 ký tự."];
        else if (!allowLegacyShortEmail && v.CompanyEmail.Length > 0 && v.CompanyEmail.LastIndexOf('@') < 5)
            errors[nameof(v.CompanyEmail)] = ["Phần trước @ của email cần ít nhất 5 ký tự."];
        Range(nameof(v.DefaultQuotationValidityDays),v.DefaultQuotationValidityDays,1,90);
        Range(nameof(v.GpsUpdateIntervalSeconds),v.GpsUpdateIntervalSeconds,10,60);
        Range(nameof(v.GpsStaleSeconds),v.GpsStaleSeconds,30,600);
        if (v.GpsStaleSeconds < 3 * v.GpsUpdateIntervalSeconds) errors[nameof(v.GpsStaleSeconds)] = ["Ngưỡng GPS cũ phải ít nhất gấp 3 lần chu kỳ cập nhật GPS."];
        Range(nameof(v.GpsRetentionHours),v.GpsRetentionHours,24,720);
        Range(nameof(v.GpsProximityMeters),v.GpsProximityMeters,50,500);
        Range(nameof(v.AdminAutoRefreshSeconds),v.AdminAutoRefreshSeconds,15,120);
        if (v.DefaultDepositPercentage is < 1 or > 99 || decimal.Round(v.DefaultDepositPercentage,2) != v.DefaultDepositPercentage)
            errors[nameof(v.DefaultDepositPercentage)] = ["Tỷ lệ cọc từ 1 đến 99%, tối đa 2 chữ số thập phân."];
        Range(nameof(v.MaxFailedLoginAttempts),v.MaxFailedLoginAttempts,3,10);
        Range(nameof(v.LockoutMinutes),v.LockoutMinutes,5,120);
        Range(nameof(v.TemporaryPasswordHours),v.TemporaryPasswordHours,1,168);
        Range(nameof(v.CustomerEmailVerificationHours),v.CustomerEmailVerificationHours,1,168);
        if (v.LogoBytes is null) {
            if (v.LogoContentType is not null) errors[nameof(v.LogoBytes)] = ["Thiếu dữ liệu logo."];
        } else {
            var bytes = v.LogoBytes.AsSpan();
            var png = bytes.StartsWith(new byte[] {137,80,78,71,13,10,26,10});
            var jpeg = bytes.Length >= 4 && bytes[0] == 255 && bytes[1] == 216 && bytes[2] == 255;
            if (bytes.Length is 0 or > MaxLogoBytes || !(png && v.LogoContentType == "image/png" || jpeg && v.LogoContentType == "image/jpeg"))
                errors[nameof(v.LogoBytes)] = ["Logo phải là PNG/JPG đúng nội dung, tối đa 512 KB."];
        }
        return errors;
    }
}
