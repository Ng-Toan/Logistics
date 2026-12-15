using System.Text;
using System.Text.RegularExpressions;

namespace Logistics.Contracts.Contracts;

public static class ContractTermsValidation
{
    public static bool IsEvidenceName(string? name)
    {
        if(string.IsNullOrWhiteSpace(name)||name.Length>255||name!=name.Trim()||name.EndsWith('.')
            ||name.Any(c=>char.IsControl(c)||"<>:\"/\\|?*".Contains(c)))return false;
        // Windows reserves device names even with multiple extensions (CON.signed.pdf).
        // Validate portably on every host; trimming here checks the name, never renames it.
        var stem=name.Split('.')[0].TrimEnd(' ').ToUpperInvariant();
        return stem is not ("CON" or "PRN" or "AUX" or "NUL")
            &&!System.Text.RegularExpressions.Regex.IsMatch(stem,@"\A(?:COM|LPT)[1-9¹²³]\z");
    }
    public static IReadOnlyDictionary<string, string[]> Validate(ContractTermsInput? input, bool forExport = false, string? customerType = null)
    {
        Dictionary<string, string[]> errors = [];
        if (input is null) { errors["Terms"] = ["Thiếu nội dung hợp đồng."]; return errors; }
        void Text(string key, string label, string? raw, int min, int max, bool required = false, bool letters = true)
        {
            var value=raw?.Trim() ?? "";
            string? error=value.Length==0 ? required ? $"Vui lòng nhập {label}." : null
                : value.Any(c=>char.IsControl(c)&&c is not ('\r' or '\n' or '\t')) ? $"{label} chứa ký tự điều khiển không hợp lệ."
                : value.Length<min || value.Length>max ? $"{label} cần từ {min} đến {max} ký tự."
                : letters && !value.EnumerateRunes().Any(Rune.IsLetter) ? $"{label} phải có ít nhất một chữ cái, không được chỉ nhập số hoặc ký hiệu."
                : null;
            if(error is not null)errors["Terms."+key]=[error];
        }
        Text(nameof(input.CustomerAddress), "Địa chỉ khách hàng", input.CustomerAddress, 5, 1000, forExport);
        Text(nameof(input.CustomerRepresentative), "Người đại diện khách hàng", input.CustomerRepresentative, 2, 250, forExport && customerType!="INDIVIDUAL");
        Text(nameof(input.CustomerTitle), "Chức vụ đại diện khách hàng", input.CustomerTitle, 2, 150, forExport && customerType=="BUSINESS");
        Text(nameof(input.IssuerName), "Tên bên cung cấp", input.IssuerName, 2, 250, forExport);
        Text(nameof(input.IssuerAddress), "Địa chỉ bên cung cấp", input.IssuerAddress, 5, 1000, forExport);
        var taxCode=NormalizeTaxCode(input.IssuerTaxCode);
        if(taxCode.Length==0 && forExport)
            errors["Terms.IssuerTaxCode"]=["Vui lòng nhập mã số thuế bên cung cấp."];
        else if(taxCode.Length>0 && !Regex.IsMatch(taxCode,@"\A[0-9]{10}([0-9]{3})?\z"))
            errors["Terms.IssuerTaxCode"]=["Mã số thuế bên cung cấp cần 10 hoặc 13 chữ số; mã chi nhánh có thể nhập dạng 10 số-3 số."];
        Text(nameof(input.IssuerRepresentative), "Người đại diện bên cung cấp", input.IssuerRepresentative, 2, 250, forExport);
        Text(nameof(input.IssuerTitle), "Chức vụ đại diện bên cung cấp", input.IssuerTitle, 2, 150);
        Text(nameof(input.LegalTerms), "Điều khoản hợp đồng", input.LegalTerms, 20, 20000, forExport);
        // Optional historical metadata; the contract editor no longer asks for a version.
        Text(nameof(input.LegalTermsVersion), "Phiên bản điều khoản", input.LegalTermsVersion, 1, 100, letters:false);
        Text(nameof(input.Notes), "Ghi chú", input.Notes, 2, 4000);
        if (PhoneError(input.IssuerPhone) is { } error) errors["Terms.IssuerPhone"] = [error];
        return errors;
    }

    public static string NormalizeTaxCode(string? value)
    {
        var code=value?.Trim() ?? "";
        return Regex.IsMatch(code,@"\A[0-9]{10}-[0-9]{3}\z") ? code.Replace("-","") : code;
    }
    public static string NormalizePhone(string? value)
    {
        var number=value?.Trim() ?? "";
        return number.StartsWith("+84",StringComparison.Ordinal) ? "0"+number[3..] : number;
    }
    public static string? PhoneError(string? value)
    {
        var number=NormalizePhone(value);
        if(number.Length==0 || Regex.IsMatch(number,@"\A0[35789][0-9]{8}\z"))return null;
        if(Regex.IsMatch(number,@"\A02[0-9]{9}\z"))
        {
            var subscriber=number.StartsWith("024",StringComparison.Ordinal)||number.StartsWith("028",StringComparison.Ordinal) ? 3 : 4;
            if(number[subscriber] is >= '2' and <= '9')return null;
        }
        return "Điện thoại bên cung cấp phải là số Việt Nam: di động 10 số đầu 03, 05, 07, 08, 09 hoặc cố định 11 số đầu 02; chấp nhận +84 thay số 0 đầu.";
    }

    public static ContractTermsInput Normalize(ContractTermsInput v) => v with {
        CustomerAddress=v.CustomerAddress?.Trim() ?? "", CustomerRepresentative=v.CustomerRepresentative?.Trim() ?? "", CustomerTitle=v.CustomerTitle?.Trim() ?? "",
        IssuerName=v.IssuerName?.Trim() ?? "", IssuerAddress=v.IssuerAddress?.Trim() ?? "", IssuerTaxCode=NormalizeTaxCode(v.IssuerTaxCode),
        IssuerRepresentative=v.IssuerRepresentative?.Trim() ?? "", IssuerTitle=v.IssuerTitle?.Trim() ?? "", IssuerPhone=NormalizePhone(v.IssuerPhone),
        LegalTerms=v.LegalTerms?.Trim() ?? "", LegalTermsVersion=v.LegalTermsVersion?.Trim() ?? "", Notes=v.Notes?.Trim() ?? ""
    };
}
