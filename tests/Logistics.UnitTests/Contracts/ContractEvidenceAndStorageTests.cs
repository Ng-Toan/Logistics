using Logistics.Application.Contracts;
using Logistics.Contracts.Contracts;
using Logistics.Infrastructure.Contracts;
using Microsoft.Extensions.Options;
using SkiaSharp;
using System.Security.Cryptography;

namespace Logistics.UnitTests.Contracts;

public sealed class ContractValidationBoundaryTests
{
 [Theory]
 [InlineData("CustomerAddress",1000,true)] [InlineData("CustomerRepresentative",250,true)]
 [InlineData("CustomerTitle",150,false)] [InlineData("IssuerName",250,true)]
 [InlineData("IssuerAddress",1000,true)]
 [InlineData("IssuerRepresentative",250,true)] [InlineData("IssuerTitle",150,false)]
 [InlineData("LegalTerms",20000,true)] [InlineData("LegalTermsVersion",100,false)] [InlineData("Notes",4000,false)]
 public void Every_terms_field_checks_exact_limit_over_limit_null_whitespace_and_controls(string field,int max,bool required)
 {
  var property=typeof(ContractTermsInput).GetProperty(field)!;
  var input=new ContractTermsInput();var key="Terms."+field;
  property.SetValue(input,new string('Á',max));Assert.DoesNotContain(key,ContractInputValidation.Validate(input).Keys);
  property.SetValue(input,new string('Á',max+1));Assert.Contains(key,ContractInputValidation.Validate(input).Keys);
  foreach(var text in new string?[]{null,""," \t\r\n"})
  {
   property.SetValue(input,text);Assert.DoesNotContain(key,ContractInputValidation.Validate(input).Keys);
   Assert.Equal(required,ContractInputValidation.Validate(input,true).ContainsKey(key));
  }
  property.SetValue(input,"A\0B");Assert.Contains(key,ContractInputValidation.Validate(input).Keys);
 }
 [Fact]public void Null_terms_and_unsafe_file_names_fail_closed()
 {
  Assert.Contains("Terms",ContractInputValidation.Validate(null).Keys);
  foreach(var name in new string?[]{null,"","../x.pdf","a\\b.pdf","a:b.pdf","x.pdf ","x.pdf.","CON.signed.pdf","a\n.pdf",new string('a',252)+".pdf"})
   Assert.False(ContractInputValidation.IsEvidenceName(name));
  Assert.True(ContractInputValidation.IsEvidenceName(new string('a',251)+".pdf"));
 }
 private sealed class Parser : IContractEvidenceContentInspector
 {
  public int Calls;
  public Task<bool> IsValidAsync(ReadOnlyMemory<byte> bytes,ContractEvidenceFormat format,CancellationToken ct){Calls++;return Task.FromResult(true);}
 }
 [Fact]public async Task Evidence_empty_bad_order_mime_and_all_count_size_edges()
 {
  var parser=new Parser();var options=new ContractBusinessOptions();
  ContractEvidenceFile F(int position,int size=1,string name="page.pdf",string mime="application/pdf")=>new(position,name,mime,new byte[size]);
  Assert.NotEmpty(await ContractEvidencePolicy.ValidateAsync(null,options,parser));
  Assert.NotEmpty(await ContractEvidencePolicy.ValidateAsync([],options,parser));
  Assert.NotEmpty(await ContractEvidencePolicy.ValidateAsync([null!],options,parser));
  foreach(var files in new[]{new[]{F(0)},new[]{F(2)},new[]{F(1),F(3)},new[]{F(1),F(1)}})
   Assert.NotEmpty(await ContractEvidencePolicy.ValidateAsync(files,options,parser));
  Assert.Empty(await ContractEvidencePolicy.ValidateAsync(Enumerable.Range(1,10).Select(i=>F(i)).ToArray(),options,parser));
  Assert.NotEmpty(await ContractEvidencePolicy.ValidateAsync(Enumerable.Range(1,11).Select(i=>F(i)).ToArray(),options,parser));
  foreach(var bad in new[]{F(1,0),F(1,5_000_001),F(1,1,"file.txt"),F(1,1,"file.png","application/pdf")})
   Assert.NotEmpty(await ContractEvidencePolicy.ValidateAsync([bad],options,parser));
  Assert.Empty(await ContractEvidencePolicy.ValidateAsync([F(1,5_000_000),F(2,5_000_000)],options,parser));
  Assert.Contains("Files",(await ContractEvidencePolicy.ValidateAsync([F(1,5_000_000),F(2,5_000_000),F(3)],options,parser)).Keys);
 }
 [Theory] [InlineData(SKEncodedImageFormat.Png,ContractEvidenceFormat.Png,"page.png","image/png")]
 [InlineData(SKEncodedImageFormat.Jpeg,ContractEvidenceFormat.Jpeg,"page.jpg","image/jpeg")]
 public async Task Real_image_decoder_accepts_valid_bytes_and_rejects_forged_extension_and_damage(SKEncodedImageFormat encoding,ContractEvidenceFormat format,string name,string mime)
 {
  using var bitmap=new SKBitmap(24,24);bitmap.Erase(SKColors.Blue);
  using var image=SKImage.FromBitmap(bitmap);using var encoded=image.Encode(encoding,90);var bytes=encoded.ToArray();var copy=bytes.ToArray();
  var inspector=new ContractEvidenceInspector();
  Assert.Empty(await ContractEvidencePolicy.ValidateAsync([new(1,name,mime,bytes)],new(),inspector));
  Assert.True(await inspector.IsValidAsync(bytes,format,default));Assert.Equal(copy,bytes);
  Assert.False(await inspector.IsValidAsync(bytes[..16],format,default));
  Assert.False(await inspector.IsValidAsync("not an image"u8.ToArray(),format,default));
  Assert.NotEmpty(await ContractEvidencePolicy.ValidateAsync([new(1,"pretend.pdf","application/pdf",bytes)],new(),inspector));
 }
 [Fact]public async Task Real_pdf_parser_accepts_generated_pdf_rejects_truncated_bytes_and_honors_cancellation()
 {
  var fixture=ContractOperationsTests.PdfFixture();
  var bytes=await new ContractPdfRenderer().RenderAsync("CON-VALIDATION",fixture.Snapshot,fixture.Terms,default);
  var inspector=new ContractEvidenceInspector();
  Assert.Empty(await ContractEvidencePolicy.ValidateAsync([new(1,"signed-test.pdf","application/pdf",bytes)],new(),inspector));
  Assert.False(await inspector.IsValidAsync(bytes[..32],ContractEvidenceFormat.Pdf,default));
  using var cancelled=new CancellationTokenSource();cancelled.Cancel();
  await Assert.ThrowsAnyAsync<OperationCanceledException>(()=>inspector.IsValidAsync(bytes,ContractEvidenceFormat.Pdf,cancelled.Token));
 }
}

public sealed class ContractStorageFailureTests
{
 [Fact]public async Task Locked_document_is_storage_unavailable_without_leaking_path_or_modifying_bytes()
 {
  var root=Path.Combine(Path.GetTempPath(),"log25-storage-"+Guid.NewGuid().ToString("N"));Directory.CreateDirectory(root);
  var key=Guid.NewGuid().ToString("N")+".bin";var path=Path.Combine(root,key);var bytes="SYNTHETIC STORAGE BYTES"u8.ToArray();await File.WriteAllBytesAsync(path,bytes);
  try
  {
   var store=new ContractFileStore(Options.Create(new ContractStorageOptions{RootPath=root}));
   using(var exclusive=new FileStream(path,FileMode.Open,FileAccess.Read,FileShare.None))
   {
    var error=await Assert.ThrowsAsync<ContractUnavailableException>(()=>store.ReadAsync(key,bytes.Length,Convert.ToHexStringLower(SHA256.HashData(bytes)),default));
    Assert.DoesNotContain(root,error.Message);
   }
   Assert.Equal(bytes,await File.ReadAllBytesAsync(path));
  }
  finally{File.Delete(path);Directory.Delete(root);}
 }
}
