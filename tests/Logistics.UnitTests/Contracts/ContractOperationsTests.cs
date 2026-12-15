using System.Security.Cryptography;
using Logistics.Application.Contracts;
using Logistics.Contracts.Contracts;
using Logistics.Infrastructure.Contracts;
using Logistics.Infrastructure.Email;
using Microsoft.Extensions.Options;
using MimeKit;
using PdfSharp.Pdf.IO;
using SkiaSharp;

namespace Logistics.UnitTests.Contracts;

public sealed class ContractOperationsTests
{
 [Fact]public void Legacy_signed_historical_status_is_needs_review_not_no_active_contract()
 {
  var result=ContractFoundationRules.Resolve(null,[new(9,Logistics.Domain.Enums.ContractStatus.Superseded,DateTimeOffset.Parse("2020-01-01T00:00:00Z"))]);
  Assert.Equal(CurrentContractState.NeedsReview,result.State);Assert.False(result.CanProceed);
 }
 [Theory][InlineData("../signed.pdf",false)][InlineData("C:evil.pdf",false)][InlineData("CON.pdf",false)]
 [InlineData("signed\r\n.pdf",false)][InlineData("LPT1.png",false)][InlineData("Hợp đồng đã ký - trang 1.pdf",true)]
 [InlineData("CON.signed.pdf",false)][InlineData("NUL .pdf",false)][InlineData("LPT¹.png",false)]
 [InlineData("contract.signed.v2.pdf",true)]
 public void Evidence_name_is_metadata_not_a_path_or_device(string name,bool valid)
  =>Assert.Equal(valid,ContractInputValidation.IsEvidenceName(name));
 [Theory][InlineData(false,false,false)][InlineData(true,false,false)][InlineData(false,true,false)][InlineData(true,true,true)]
 public void Customer_eligibility_is_checked_again_when_writing(bool active,bool verified,bool allowed)
 {
  var customer=new Logistics.Domain.Entities.Customer{IsActive=active,EmailVerifiedAt=verified?DateTimeOffset.Parse("2030-01-01T00:00:00Z"):null};
  Assert.Equal(allowed,Logistics.Application.Quotations.QuotationDraftRules.ValidateCustomer(customer).Count==0);
  Assert.NotEmpty(Logistics.Application.Quotations.QuotationDraftRules.ValidateCustomer(null));
 }
 [Theory]
 [InlineData(" 0901234567 ",true)] [InlineData("090 1234567",false)] [InlineData("090123456",false)]
 [InlineData("09012345678",false)] [InlineData("090123456789",false)] [InlineData("1901234567",false)]
 [InlineData("０９０１２３４５６７",false)] [InlineData("09012a4567",false)]
 public void Editable_phone_trim_only_at_edges(string phone,bool expected)
 {
  var v=new ContractTermsInput{IssuerPhone=phone};Assert.Equal(expected,!ContractInputValidation.Validate(v).ContainsKey("Terms.IssuerPhone"));
  Assert.Equal(phone.Trim(),ContractInputValidation.Normalize(v).IssuerPhone);Assert.Equal(phone,v.IssuerPhone);
 }
 [Fact]public void Draft_can_be_incomplete_but_export_requires_verified_legal_fields()
 {
  Assert.Empty(ContractInputValidation.Validate(new()));
  var errors=ContractInputValidation.Validate(new(),true);Assert.Contains("Terms.IssuerName",errors.Keys);Assert.Contains("Terms.CustomerAddress",errors.Keys);Assert.Contains("Terms.LegalTerms",errors.Keys);
  Assert.Contains("Terms.Notes",ContractInputValidation.Validate(new(){Notes=new string('x',4001)}).Keys);
  Assert.Contains("Terms.IssuerName",ContractInputValidation.Validate(new(){IssuerName="A\0B"}).Keys);
  Assert.Equal("",ContractInputValidation.Normalize(new(){IssuerName=null!}).IssuerName);
 }
 [Fact]public void Signing_minute_precision_does_not_invent_seconds_or_reject_same_minute()
 {
  var exported=DateTimeOffset.Parse("2030-01-01T01:02:42Z");var now=exported.AddSeconds(10);
  Assert.True(ContractLifecycleRules.IsSigningTimeValid(DateTimeOffset.Parse("2030-01-01T08:02:00+07:00"),exported,now));
  Assert.False(ContractLifecycleRules.IsSigningTimeValid(exported.AddMinutes(1),exported,now));
  Assert.False(ContractLifecycleRules.IsSigningTimeValid(DateTimeOffset.Parse("2030-01-01T01:01:00Z"),exported,now));
 }
 [Theory][InlineData(1,1)][InlineData(2,5)][InlineData(3,15)]
 public void Recoverable_retry_uses_bounded_schedule(int cycle,int minutes)
 {Assert.Equal(TimeSpan.FromMinutes(minutes),ContractEmailPolicy.RetryDelay(cycle,true));Assert.Null(ContractEmailPolicy.RetryDelay(cycle,false));}
 [Fact]public void Recovery_keeps_completed_unknown_attempt_immutable_and_never_invents_success()
 {
  var unknown=ContractEmailPolicy.Recover("UNKNOWN",true,null,"SMTP_OUTCOME_UNKNOWN",false);
  Assert.False(unknown.CloseAttempt);Assert.Equal("UNKNOWN",unknown.Result.State);Assert.Null(unknown.SuccessAt);
  var lost=ContractEmailPolicy.Recover("PROCESSING",false,null,null,false);Assert.True(lost.CloseAttempt);Assert.Equal("UNKNOWN",lost.Result.State);
  var success=DateTimeOffset.Parse("2030-01-01T00:00:00Z");var ack=ContractEmailPolicy.Recover("SENT",true,success,null,false);
  Assert.Equal(success,ack.SuccessAt);Assert.False(ack.CloseAttempt);Assert.Equal("SENT",ack.Result.State);
  Assert.Equal("UNKNOWN",ContractEmailPolicy.Recover("SENT",true,null,null,false).Result.State);
 }
 [Fact]public async Task Missing_payment_adapter_is_unavailable_never_fake_success()
 {
  var adapter=new UnavailableContractDepositGateway();await Assert.ThrowsAsync<ContractUnavailableException>(()=>adapter.GetOrCreateAsync(1,default));await Assert.ThrowsAsync<ContractUnavailableException>(()=>adapter.ReadAsync(1,default));
  Assert.Null(ContractEmailPolicy.RetryDelay(4,true));Assert.False(ContractEmailPolicy.IsPaymentUrl("http://example.invalid"));Assert.False(ContractEmailPolicy.IsPaymentUrl("https://user:password@example.invalid"));
  Assert.True(ContractEmailPolicy.IsSystemPaymentUrl("https://api.example.invalid/payment/123","https://api.example.invalid/"));
  Assert.False(ContractEmailPolicy.IsSystemPaymentUrl("https://sandbox.vnpayment.vn/start","https://api.example.invalid/"));
 }
 [Fact]public async Task Real_decoder_rejects_forged_or_truncated_images_and_pdf()
 {
  var inspector=new ContractEvidenceInspector();using var bitmap=new SKBitmap(32,32);bitmap.Erase(SKColors.Blue);using var image=SKImage.FromBitmap(bitmap);using var png=image.Encode(SKEncodedImageFormat.Png,100);var bytes=png.ToArray();
  Assert.True(await inspector.IsValidAsync(bytes,ContractEvidenceFormat.Png,default));
  Assert.False(await inspector.IsValidAsync(bytes,ContractEvidenceFormat.Jpeg,default));
  Assert.False(await inspector.IsValidAsync(bytes[..24],ContractEvidenceFormat.Png,default));
  Assert.False(await inspector.IsValidAsync("%PDF-1.7 forged"u8.ToArray(),ContractEvidenceFormat.Pdf,default));
  Assert.False(await inspector.IsValidAsync(new byte[5_000_001],ContractEvidenceFormat.Png,default));
 }
 internal static (ContractSnapshotData Snapshot,ContractTermsInput Terms) PdfFixture(int lines=1)
 {
  var terms=new ContractTermsInput{CustomerAddress="Địa chỉ dữ liệu kiểm thử",CustomerRepresentative="Đại diện khách thử nghiệm",IssuerName="BÊN CUNG CẤP - DỮ LIỆU KIỂM THỬ",IssuerAddress="Địa chỉ giả lập, không dùng ký thực tế",IssuerTaxCode="0000000000",IssuerRepresentative="Đại diện thử nghiệm",LegalTerms="NỘI DUNG KIỂM THỬ BỐ CỤC, KHÔNG PHẢI ĐIỀU KHOẢN PHÁP LÝ ĐỂ KÝ.\n"+new string('a',200),LegalTermsVersion="test-v1"};
  var data=new ContractSnapshotData(1,1,1,1,new(1,"Khách hàng kiểm thử","Địa chỉ kiểm thử",null,"test@example.invalid","0901234567","INDIVIDUAL"),new(null,terms.IssuerName,terms.IssuerAddress,terms.IssuerTaxCode,null,null),
   [new(1,"PICKUP",1,"Điểm lấy thử nghiệm ở Thành phố Hồ Chí Minh & <ký tự>",10,106),new(2,"DELIVERY",2,"Điểm giao kiểm thử",11,107)],
   [new(1,"Hàng thử nghiệm",1,2,.125m,"kiện")],Enumerable.Range(1,lines).Select(i=>new SnapshotCharge($"Khoản phí số {i}: tiếng Việt có dấu, mô tả dài để kiểm tra xuống dòng & <ký tự>",.125m,800m,100m)).ToArray(),new(lines*100m,30,lines*30m,lines*70m),terms.LegalTerms,terms.LegalTermsVersion,new(48,"FIRST_RECORDED_CONTRACT_EMAIL_SUCCESS",true));
  return(data,terms);
 }
 [Fact]public async Task Handling_breakdown_and_amounts_survive_contract_snapshot_and_real_pdf_render()
 {
  var f=PdfFixture();
  var handling=new Logistics.Contracts.Quotations.HandlingPriceBasis(9,DateTimeOffset.Parse("2026-12-15T00:00:00+07:00"),
   [new(1,1,"Pickup",f.Snapshot.Stops[0].Address,"COMPANY",1000,500,1000,250000),new(2,2,"Delivery",f.Snapshot.Stops[1].Address,"CUSTOMER",1000,null,null,0)]);
  var basis=new Logistics.Contracts.Quotations.QuotationRouteBasis(7,3,"Xe mẫu",5,100000,0,30000,[]){Handling=handling};
  var data=f.Snapshot with {PricingBasis=basis,Charges=[new("Cước vận chuyển",1,100000,100000),new("Bốc/dỡ tại điểm lấy",1,250000,250000)],Amounts=new(350000,30,105000,245000)};
  var json=System.Text.Json.JsonSerializer.Serialize(data);var restored=System.Text.Json.JsonSerializer.Deserialize<ContractSnapshotData>(json)!;
  Assert.Equal(250000,restored.PricingBasis!.Handling!.TotalVnd);Assert.Equal(350000,restored.Charges.Sum(c=>c.Amount));Assert.Empty(ContractSnapshotValidator.Validate(restored));
  var bytes=await new ContractPdfRenderer().RenderAsync("CON-HANDLING",restored,f.Terms,default);using var stream=new MemoryStream(bytes);using var doc=PdfReader.Open(stream,PdfDocumentOpenMode.Import);Assert.True(doc.PageCount>0);
 }
 [Theory][InlineData(null)][InlineData("")][InlineData("test-v1")]
 public async Task Export_accepts_complete_terms_without_version_and_keeps_historical_metadata(string? version)
 {
  var f=PdfFixture();
  var terms=f.Terms with {LegalTermsVersion=version!};
  var snapshot=f.Snapshot with {LegalTermsVersion=version};
  Assert.Empty(ContractInputValidation.Validate(terms,true,"INDIVIDUAL"));
  Assert.Empty(ContractSnapshotValidator.Validate(snapshot));
  var bytes=await new ContractPdfRenderer().RenderAsync("CON-TERMS-TEST",snapshot,terms,default);
  using var stream=new MemoryStream(bytes);using var doc=PdfReader.Open(stream,PdfDocumentOpenMode.Import);
  Assert.True(doc.PageCount>0);
  Assert.Equal(version,terms.LegalTermsVersion);
  Assert.Equal(version,snapshot.LegalTermsVersion);
 }
 [Fact]public async Task Pdf_is_real_multipage_with_vietnamese_font_and_can_be_reopened()
 {
  var f=PdfFixture(80);var bytes=await new ContractPdfRenderer().RenderAsync("CON-TEST",f.Snapshot,f.Terms,default);
  using var stream=new MemoryStream(bytes);using var doc=PdfReader.Open(stream,PdfDocumentOpenMode.Import);Assert.True(doc.PageCount>=3);
  var output=Environment.GetEnvironmentVariable("LOGISTICS_LOG25_PDF_PREVIEW");
  if(!string.IsNullOrWhiteSpace(output)){Assert.True(Path.IsPathFullyQualified(output));await File.WriteAllBytesAsync(output,bytes);}
 }
 [Theory][InlineData(false)][InlineData(true)]public async Task Customer_type_pdf_samples_render_without_changing_frozen_files(bool business)
 {
  var f=PdfFixture();var s=f.Snapshot with {Customer=f.Snapshot.Customer with {Name=business?"CÔNG TY KIỂM THỬ":"NGUYỄN VĂN KIỂM THỬ",CustomerType=business?"BUSINESS":"INDIVIDUAL",TaxCode=business?"0123456789":null,Phone="+84901234567"}};
  var t=f.Terms with {CustomerRepresentative=business?"TRẦN THỊ ĐẠI DIỆN":"",CustomerTitle=business?"Giám đốc":""};
  var bytes=await new ContractPdfRenderer().RenderAsync("CON-TYPE-TEST",s,t,default);Assert.True(bytes.Length>1000);
  var dir=Environment.GetEnvironmentVariable("LOGISTICS_CUSTOMER_TYPE_PDF_PREVIEW");if(!string.IsNullOrEmpty(dir))await File.WriteAllBytesAsync(Path.Combine(dir,business?"business.pdf":"individual.pdf"),bytes);
 }
 private sealed class Store(byte[] bytes) : IContractFileStore
 {
  public Task<string> PutAsync(ReadOnlyMemory<byte> b,CancellationToken ct)=>throw new NotSupportedException();
  public Task<byte[]> ReadAsync(string key,long n,string hash,CancellationToken ct)=>Task.FromResult(bytes);
 }
 [Fact]public async Task Mime_keeps_original_attachment_bytes_and_snapshot_recipient()
 {
  var bytes="original signed evidence bytes"u8.ToArray();var payload=new ContractEmailPayload(1,"CON-TEST <encoded>",2,"verified@example.invalid",100005,30002,DateTimeOffset.Parse("2026-10-20T00:00:00Z"),[new("opaque","trang-1.pdf","application/pdf",bytes.Length,Convert.ToHexStringLower(SHA256.HashData(bytes)))]);
  payload=ContractMimeMessage.Freeze(payload);
  var frozenSubject=payload.Subject;var frozenTemplate=payload.HtmlTemplate;
  Assert.Contains("100.005",frozenTemplate);Assert.DoesNotContain("__LOG25_PAYMENT_URL__",payload.Subject);
  using var mime=await ContractMimeMessage.Build(payload,"https://payment.example.invalid/deposit/1",new(){FromEmail="sender@example.invalid",FromName="TEST"},new Store(bytes),default);
  using var replay=await ContractMimeMessage.Build(payload with {Number="CHANGED",Total=999},"https://payment.example.invalid/deposit/1",new(){FromEmail="sender@example.invalid"},new Store(bytes),default);
  Assert.Equal(frozenSubject,replay.Subject);Assert.Equal(mime.HtmlBody,replay.HtmlBody);
  Assert.Equal(payload.Recipient,Assert.Single(mime.To.Mailboxes).Address);Assert.DoesNotContain("<encoded>",mime.HtmlBody);Assert.Contains("&lt;encoded&gt;",mime.HtmlBody);
  var attachment=Assert.Single(mime.Attachments.OfType<MimePart>());using var decoded=new MemoryStream();Assert.NotNull(attachment.Content);attachment.Content.DecodeTo(decoded);Assert.Equal(bytes,decoded.ToArray());
  Assert.Contains(mime.BodyParts,p=>p.ContentType.MimeType=="image/png");Assert.DoesNotContain("chưa bao gồm VAT",mime.HtmlBody);
 }
 [Fact]public async Task Near_limit_mime_serializes_the_entire_evidence_bundle_without_compression()
 {
  var bytes=new byte[5_000_000];RandomNumberGenerator.Fill(bytes);
  var hash=Convert.ToHexStringLower(SHA256.HashData(bytes));
  var payload=new ContractEmailPayload(1,"CON-MIME-LIMIT-TEST",1,"sink@example.invalid",100005,30002,DateTimeOffset.Parse("2026-10-20T00:00:00Z"),
   [new("test-1","page-1.pdf","application/pdf",bytes.Length,hash),new("test-2","page-2.pdf","application/pdf",bytes.Length,hash)]);
  payload=ContractMimeMessage.Freeze(payload);
  using var mime=await ContractMimeMessage.Build(payload,"https://test.example.invalid/payment/1",new(){FromEmail="test@example.invalid"},new Store(bytes),default);
  using var stream=new MemoryStream();await mime.WriteToAsync(stream);Assert.InRange(stream.Length,13_000_000,15_000_000);
  stream.Position=0;using var parsed=await MimeMessage.LoadAsync(stream);Assert.Equal(2,parsed.Attachments.Count());
  foreach(var file in parsed.Attachments.OfType<MimePart>()){using var output=new MemoryStream();file.Content!.DecodeTo(output);Assert.Equal(hash,Convert.ToHexStringLower(SHA256.HashData(output.ToArray())));}
 }
}
