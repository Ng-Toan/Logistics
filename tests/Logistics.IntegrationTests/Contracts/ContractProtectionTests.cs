using Logistics.Api.Quotations;
using Logistics.Application.Contracts;
using Logistics.Infrastructure.Contracts;
using Microsoft.Extensions.Options;
using System.Security.Cryptography;

namespace Logistics.IntegrationTests.Contracts;

// Real file/protection provider only, on a new GUID directory in OS TEMP.
// No database, SMTP, environment configuration or existing keyring is used.
public sealed class ContractProtectionTests
{
 [Fact]public void Quotation_keyring_survives_provider_restart_and_reports_missing_directory_precisely()
 {
  var root=NewDirectory();
  try
  {
   var options=Options.Create(new Logistics.Infrastructure.Quotations.QuotationDeliveryOptions
    {Enabled=true,PublicBaseUrl="https://localhost:7202",KeyRingPath=root});
   var mail=Options.Create(new Logistics.Infrastructure.Email.SmtpOptions
    {Host="smtp.example.invalid",Username="synthetic",Password="synthetic-test-only",FromEmail="test@example.invalid"});
   var first=new QuotationPayloadProtector(options,mail);
   var encrypted=first.Protect("SYNTHETIC CONFIGURATION PROBE");
   Assert.NotEqual("SYNTHETIC CONFIGURATION PROBE",encrypted);
   Assert.Equal("SYNTHETIC CONFIGURATION PROBE",new QuotationPayloadProtector(options,mail).Unprotect(encrypted));
   Assert.NotEmpty(Directory.GetFiles(root,"*.xml"));
   var otherApp=Options.Create(new Logistics.Infrastructure.Quotations.QuotationDeliveryOptions
    {Enabled=true,PublicBaseUrl="https://localhost:7202",KeyRingPath=root,ApplicationName="different-test-app"});
   Assert.Throws<Logistics.Application.Quotations.QuotationDeliveryUnavailableException>(()=>new QuotationPayloadProtector(otherApp,mail).Unprotect(encrypted));
   options.Value.KeyRingPath=Path.Combine(root,"missing");
   var error=Assert.Throws<Logistics.Application.Quotations.QuotationDeliveryUnavailableException>(()=>new QuotationPayloadProtector(options,mail).EnsureReady());
   Assert.Contains("Không truy cập được",error.Message);
  }
  finally{RemoveOwned(root);}
 }
 private static string NewDirectory()
 {
  var path=Path.Combine(Path.GetTempPath(),"log25-test-"+Guid.NewGuid().ToString("N"));Directory.CreateDirectory(path);return path;
 }
 private static void RemoveOwned(string path)
 {
  var parent=Path.GetFullPath(Path.GetDirectoryName(path)!);var temp=Path.GetFullPath(Path.GetTempPath()).TrimEnd(Path.DirectorySeparatorChar);
  Assert.Equal(temp,parent,StringComparer.OrdinalIgnoreCase);Assert.StartsWith("log25-test-",Path.GetFileName(path));Directory.Delete(path,true);
 }
 [Fact]public void Contract_keyring_reopens_payload_with_new_provider_but_rejects_other_application()
 {
  var root=NewDirectory();
  try
  {
   var config=Options.Create(new ContractEmailOptions{KeyRingPath=root,ApplicationName="LOG25-Test-Only"});
   var first=new ContractEmailProtector(config);var encrypted=first.Protect("SYNTHETIC ONLY - not a token");
   Assert.DoesNotContain("SYNTHETIC",encrypted);Assert.Equal("SYNTHETIC ONLY - not a token",new ContractEmailProtector(config).Unprotect(encrypted));
   var other=new ContractEmailProtector(Options.Create(new ContractEmailOptions{KeyRingPath=root,ApplicationName="Other-Test"}));
   Assert.Throws<ContractUnavailableException>(()=>other.Unprotect(encrypted));
  }
  finally{RemoveOwned(root);}
 }
 [Fact]public async Task File_store_preserves_bytes_and_rejects_traversal_or_hash_mismatch()
 {
  var root=NewDirectory();
  try
  {
   var store=new ContractFileStore(Options.Create(new ContractStorageOptions{RootPath=root}));var bytes="unchanged signed bytes"u8.ToArray();
   var key=await store.PutAsync(bytes,default);var hash=Convert.ToHexStringLower(SHA256.HashData(bytes));
   Assert.Equal(bytes,await store.ReadAsync(key,bytes.Length,hash,default));
   await Assert.ThrowsAsync<ContractUnavailableException>(()=>store.ReadAsync("../outside",bytes.Length,hash,default));
   await Assert.ThrowsAsync<ContractUnavailableException>(()=>store.ReadAsync(key,bytes.Length,new string('0',64),default));
   await Assert.ThrowsAsync<ContractUnavailableException>(()=>store.ReadAsync(key,bytes.Length+1,hash,default));
  }
  finally{RemoveOwned(root);}
 }
}
