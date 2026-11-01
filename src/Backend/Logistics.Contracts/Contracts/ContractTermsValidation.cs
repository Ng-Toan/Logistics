using Logistics.Contracts.Contracts;
using Logistics.Contracts.Quotations;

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
        void Text(string key, string? value, int max, bool required = false)
        {
            if ((required && string.IsNullOrWhiteSpace(value)) || value?.Length > max || value?.Any(c => char.IsControl(c) && c is not ('\r' or '\n' or '\t')) == true)
                errors["Terms." + key] = [$"Nội dung không hợp lệ hoặc vượt {max} ký tự."];
        }
        Text(nameof(input.CustomerAddress), input.CustomerAddress, 1000, forExport);
        Text(nameof(input.CustomerRepresentative), input.CustomerRepresentative, 250, forExport && customerType!="INDIVIDUAL");
        Text(nameof(input.CustomerTitle), input.CustomerTitle, 150, forExport && customerType=="BUSINESS");
        Text(nameof(input.IssuerName), input.IssuerName, 250, forExport);
        Text(nameof(input.IssuerAddress), input.IssuerAddress, 1000, forExport);
        Text(nameof(input.IssuerTaxCode), input.IssuerTaxCode, 30, forExport);
        Text(nameof(input.IssuerRepresentative), input.IssuerRepresentative, 250, forExport);
        Text(nameof(input.IssuerTitle), input.IssuerTitle, 150);
        Text(nameof(input.LegalTerms), input.LegalTerms, 20000, forExport);
        Text(nameof(input.LegalTermsVersion), input.LegalTermsVersion, 100, forExport);
        Text(nameof(input.Notes), input.Notes, 4000);
        if (QuotationValidation.PhoneError(input.IssuerPhone, false) is { } error) errors["Terms.IssuerPhone"] = [error];
        return errors;
    }

    public static ContractTermsInput Normalize(ContractTermsInput v) => v with {
        CustomerAddress=v.CustomerAddress?.Trim() ?? "", CustomerRepresentative=v.CustomerRepresentative?.Trim() ?? "", CustomerTitle=v.CustomerTitle?.Trim() ?? "",
        IssuerName=v.IssuerName?.Trim() ?? "", IssuerAddress=v.IssuerAddress?.Trim() ?? "", IssuerTaxCode=v.IssuerTaxCode?.Trim() ?? "",
        IssuerRepresentative=v.IssuerRepresentative?.Trim() ?? "", IssuerTitle=v.IssuerTitle?.Trim() ?? "", IssuerPhone=v.IssuerPhone?.Trim() ?? "",
        LegalTerms=v.LegalTerms?.Trim() ?? "", LegalTermsVersion=v.LegalTermsVersion?.Trim() ?? "", Notes=v.Notes?.Trim() ?? ""
    };
}
