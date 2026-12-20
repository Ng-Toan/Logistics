namespace Logistics.Contracts.Settings;

public sealed record DocumentBranding(string CompanyName, string CompanyAddress, string CompanyEmail,
    byte[]? LogoBytes, string? LogoContentType, string QuotationNote)
{
    public static DocumentBranding From(SystemSettingsData v) => new(v.CompanyName,v.CompanyAddress,v.CompanyEmail,
        v.LogoBytes,v.LogoContentType,v.DefaultQuotationNote);
}
