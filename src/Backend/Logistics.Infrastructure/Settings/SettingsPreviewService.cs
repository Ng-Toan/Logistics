using Logistics.Application.Contracts;
using Logistics.Application.Quotations;
using Logistics.Contracts.Contracts;
using Logistics.Contracts.Settings;

namespace Logistics.Infrastructure.Settings;

// Pure sample rendering. No repositories, writes, mail, tokens, real customers or contracts.
public sealed class SettingsPreviewService(IContractPdfRenderer pdf,TimeProvider clock)
{
    public string Quotation(SystemSettingsData input)
    {
        var v=SettingsContentValidation.Validate(input);
        var page=new QuotationPublicPage("MẪU — KHÔNG PHÁT HÀNH",1,clock.GetUtcNow().AddDays(v.DefaultQuotationValidityDays),1_000_000,
            [new("Phí vận chuyển minh họa",1,900_000,900_000),new("Phí bốc xếp minh họa",1,100_000,100_000)],false,"") {
                CustomerName="KHÁCH HÀNG MINH HỌA",Branding=DocumentBranding.From(v)
            };
        var html=QuotationSheetTemplate.Document("<p><strong>BẢN XEM TRƯỚC — KHÔNG CÓ GIÁ TRỊ PHÁT HÀNH</strong></p>"+QuotationSheetTemplate.Body(page),"Xem trước báo giá mẫu");
        return html.Replace("<head>","<head><meta http-equiv=\"Content-Security-Policy\" content=\"default-src 'none'; img-src data:; style-src 'unsafe-inline'; form-action 'none'; base-uri 'none'\">");
    }
    public Task<byte[]> ContractAsync(SystemSettingsData input,CancellationToken ct)
    {
        var v=SettingsContentValidation.Validate(input);
        var amounts=ContractBusinessPolicy.CalculateDeposit(1_000_000,v.DefaultDepositPercentage);
        var terms=new ContractTermsInput {
            CustomerAddress="Địa chỉ khách hàng minh họa",CustomerRepresentative="Khách hàng minh họa",
            IssuerName=v.CompanyName,IssuerAddress=v.CompanyAddress,IssuerTaxCode=v.CompanyTaxCode,IssuerPhone=v.CompanyPhone,
            IssuerRepresentative=v.IssuerRepresentative,IssuerTitle=v.IssuerTitle,
            LegalTerms=string.IsNullOrEmpty(v.DefaultLegalTerms)?"Chưa nhập điều khoản hợp đồng mẫu.":v.DefaultLegalTerms,
            Notes="BẢN XEM TRƯỚC — DỮ LIỆU MINH HỌA, KHÔNG CÓ GIÁ TRỊ KÝ KẾT."
        };
        var data=new ContractSnapshotData(1,1,1,1,
            new(null,"KHÁCH HÀNG MINH HỌA",terms.CustomerAddress,null,null,null,"INDIVIDUAL"),
            new(null,v.CompanyName,v.CompanyAddress,v.CompanyTaxCode,v.CompanyEmail,v.CompanyPhone),
            [],[],[new("Phí vận chuyển minh họa",1,1_000_000,1_000_000)],
            new(amounts.Total,amounts.Percentage,amounts.Deposit,amounts.Remaining),terms.LegalTerms,null,new(48,"FIRST_RECORDED_CONTRACT_EMAIL_SUCCESS",true)) {
                CompanyLogoBytes=v.LogoBytes,CompanyLogoContentType=v.LogoContentType,CompanyEmail=v.CompanyEmail
            };
        return pdf.RenderAsync("MẪU — KHÔNG CÓ GIÁ TRỊ KÝ KẾT",data,terms,ct);
    }
}
