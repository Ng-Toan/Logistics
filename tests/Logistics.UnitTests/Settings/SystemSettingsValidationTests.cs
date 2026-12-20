using Logistics.Contracts.Settings;
using Logistics.Application.Quotations;

namespace Logistics.UnitTests.Settings;

public sealed class SystemSettingsValidationTests
{
    [Fact] public void DefaultsAndOptionalEmptyCompanyFieldsAreValid() => Assert.Empty(SystemSettingsValidation.Validate(new()));

    [Theory]
    [InlineData("CompanyName","123")][InlineData("CompanyName","A")]
    [InlineData("CompanyAddress","12345")][InlineData("CompanyAddress","Abcd")]
    [InlineData("CompanyTaxCode","123456789")][InlineData("CompanyTaxCode","123456789012")]
    [InlineData("CompanyEmail","bad-address")][InlineData("CompanyPhone","123123")]
    [InlineData("CompanyEmail","a@gmail.com")][InlineData("CompanyEmail","123@gmail.com")][InlineData("CompanyEmail","abcd@company.vn")]
    [InlineData("IssuerRepresentative","123")][InlineData("IssuerTitle","123")]
    [InlineData("DefaultLegalTerms","12345678901234567890")]
    public void InvalidCompanyFieldsAreReportedAtTheField(string field,string value) {
        var input=new SystemSettingsData();typeof(SystemSettingsData).GetProperty(field)!.SetValue(input,value);
        Assert.Contains(field,SystemSettingsValidation.Validate(input).Keys);
    }
    [Theory]
    [InlineData("DefaultQuotationValidityDays",0)][InlineData("DefaultQuotationValidityDays",91)]
    [InlineData("GpsUpdateIntervalSeconds",9)][InlineData("GpsUpdateIntervalSeconds",61)]
    [InlineData("GpsStaleSeconds",29)][InlineData("GpsStaleSeconds",601)]
    [InlineData("GpsRetentionHours",23)][InlineData("GpsRetentionHours",721)]
    [InlineData("GpsProximityMeters",49)][InlineData("GpsProximityMeters",501)]
    [InlineData("AdminAutoRefreshSeconds",14)][InlineData("AdminAutoRefreshSeconds",121)]
    [InlineData("MaxFailedLoginAttempts",2)][InlineData("MaxFailedLoginAttempts",11)]
    [InlineData("LockoutMinutes",4)][InlineData("LockoutMinutes",121)]
    [InlineData("TemporaryPasswordHours",0)][InlineData("TemporaryPasswordHours",169)]
    [InlineData("CustomerEmailVerificationHours",0)][InlineData("CustomerEmailVerificationHours",169)]
    public void NumericLimitsAreValidated(string field,int value) {
        var input=new SystemSettingsData();typeof(SystemSettingsData).GetProperty(field)!.SetValue(input,value);
        Assert.Contains(field,SystemSettingsValidation.Validate(input).Keys);
    }
    [Fact] public void StaleThresholdDependsOnUpdateInterval() {
        Assert.Contains("GpsStaleSeconds",SystemSettingsValidation.Validate(new(){GpsUpdateIntervalSeconds=60,GpsStaleSeconds=179}).Keys);
        Assert.Empty(SystemSettingsValidation.Validate(new(){GpsUpdateIntervalSeconds=60,GpsStaleSeconds=180}));
        Assert.Empty(SystemSettingsValidation.Validate(new(){GpsUpdateIntervalSeconds=10,GpsStaleSeconds=30}));
    }
    [Theory][InlineData("0")][InlineData("100")][InlineData("30.001")]
    public void DepositRequiresValidTwoDecimalPercentage(string value) => Assert.Contains("DefaultDepositPercentage",
        SystemSettingsValidation.Validate(new(){DefaultDepositPercentage=decimal.Parse(value,System.Globalization.CultureInfo.InvariantCulture)}).Keys);

    [Fact] public void CompanyIdentityNormalizesAndDoesNotRequireGmail() {
        var v=SystemSettingsValidation.Normalize(new(){CompanyTaxCode="1234567890-001",CompanyPhone="+84901234567",CompanyEmail=" contact@company.vn "});
        Assert.Equal("1234567890001",v.CompanyTaxCode);Assert.Equal("0901234567",v.CompanyPhone);Assert.Empty(SystemSettingsValidation.Validate(v));
    }
    [Fact] public void LogoRejectsSpoofedTypeOversizeAndOrphanMime() {
        Assert.Contains("LogoBytes",SystemSettingsValidation.Validate(new(){LogoBytes=[1,2,3],LogoContentType="image/png"}).Keys);
        Assert.Contains("LogoBytes",SystemSettingsValidation.Validate(new(){LogoBytes=new byte[SystemSettingsValidation.MaxLogoBytes+1],LogoContentType="image/jpeg"}).Keys);
        Assert.Contains("LogoBytes",SystemSettingsValidation.Validate(new(){LogoContentType="image/png"}).Keys);
    }
    [Fact] public void QuotationBrandingUsesItsSnapshotAndEscapesUserText() {
        var v=new SystemSettingsData {CompanyName="Công ty <script>alert(1)</script>",CompanyAddress="Địa chỉ mẫu",DefaultQuotationNote="Ghi chú <b>mẫu</b>",CompanyEmail="contact@company.vn"};
        var page=new QuotationPublicPage("QUO-1",1,DateTimeOffset.UtcNow.AddDays(7),100,[],false,""){Branding=DocumentBranding.From(v)};
        var html=QuotationSheetTemplate.Body(page);
        Assert.Contains("&lt;script&gt;",html);Assert.DoesNotContain("<script>",html);Assert.Contains("contact@company.vn",html);
        Assert.DoesNotContain("451 Lê Văn Việt",html);Assert.Contains("&lt;b&gt;",html);
        v=v with {CompanyName="Công ty mới"};Assert.DoesNotContain(v.CompanyName,QuotationSheetTemplate.Body(page));
    }
}
