namespace Logistics.Contracts.Settings;

// Values are defaults for new documents. Historical snapshots remain independent.
public sealed record SystemSettingsData
{
    public string CompanyName { get; init; } = "CÔNG TY LOGISTICS";
    public string CompanyAddress { get; init; } = "451 Lê Văn Việt";
    public string CompanyTaxCode { get; init; } = "";
    public string CompanyPhone { get; init; } = "";
    public string CompanyEmail { get; init; } = "";
    public string IssuerRepresentative { get; init; } = "";
    public string IssuerTitle { get; init; } = "";
    public byte[]? LogoBytes { get; init; }
    public string? LogoContentType { get; init; }
    public string DefaultLegalTerms { get; init; } = "";
    public string DefaultQuotationNote { get; init; } = "Đơn giá là giá cuối cùng. Tổng báo giá được chấp nhận là tổng tiền khách phải thanh toán.";
    public int DefaultQuotationValidityDays { get; init; } = 7;
    public int GpsUpdateIntervalSeconds { get; init; } = 30;
    public int GpsStaleSeconds { get; init; } = 90;
    public int GpsRetentionHours { get; init; } = 24;
    public int GpsProximityMeters { get; init; } = 100;
    public int AdminAutoRefreshSeconds { get; init; } = 30;
    public decimal DefaultDepositPercentage { get; init; } = 30;
    public int MaxFailedLoginAttempts { get; init; } = 5;
    public int LockoutMinutes { get; init; } = 15;
    public int TemporaryPasswordHours { get; init; } = 24;
    public int CustomerEmailVerificationHours { get; init; } = 24;
}

public sealed record SystemSettingsResponse(SystemSettingsData Values, long Version, DateTimeOffset? UpdatedAt);
public sealed record UpdateSystemSettingsRequest(SystemSettingsData Values, long Version);
public sealed record SettingsPreviewRequest(SystemSettingsData Values);
// Explicit allowlist for form defaults; security settings are never sent to Staff/Driver.
public sealed record DocumentDefaults(string CompanyName, string CompanyAddress, string CompanyTaxCode,
    string CompanyPhone, string CompanyEmail, string IssuerRepresentative, string IssuerTitle,
    string DefaultLegalTerms, int DefaultQuotationValidityDays, int AdminAutoRefreshSeconds);
public sealed record SystemInfoItem(string Name, string Value);
public sealed record SystemInfoResponse(IReadOnlyList<SystemInfoItem> Information, IReadOnlyList<SystemInfoItem> Integrations);
