using System.Net;
using System.Net.Http.Json;
using Logistics.Application.Contracts;
using Logistics.Contracts.Contracts;
using Logistics.IntegrationTests.Geospatial;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
namespace Logistics.IntegrationTests.Quotations;

// TestServer + EF InMemory/fake providers only. Never uses relational transactions,
// SMTP, application configuration, containers or database connections.
public sealed class ContractOperationsHttpTests
{
 [Theory]
 [InlineData("CustomerAddress")] [InlineData("CustomerRepresentative")] [InlineData("CustomerTitle")]
 [InlineData("IssuerName")] [InlineData("IssuerAddress")] [InlineData("IssuerRepresentative")]
 [InlineData("IssuerTitle")] [InlineData("LegalTerms")] [InlineData("Notes")]
 [InlineData("IssuerTaxCode")] [InlineData("IssuerPhone")]
 public async Task Direct_create_and_update_reject_numeric_only_contract_fields_before_transactions(string field)
 {
  using var factory=new GeoApiTests.GeoFactory();using var client=factory.CreateClient();
  client.DefaultRequestHeaders.Authorization=new("Bearer",factory.Token(factory.Admin));
  var terms=new ContractTermsInput();typeof(ContractTermsInput).GetProperty(field)!.SetValue(terms,"123123");
  var create=await client.PostAsJsonAsync("/api/contracts",new CreateContractInput(1,terms));
  Assert.Equal(HttpStatusCode.BadRequest,create.StatusCode);Assert.Contains("Terms."+field,await create.Content.ReadAsStringAsync());
  var update=await client.PostAsJsonAsync("/api/contracts/1/draft",new UpdateContractInput(1,terms));
  Assert.Equal(HttpStatusCode.BadRequest,update.StatusCode);Assert.Contains("Terms."+field,await update.Content.ReadAsStringAsync());
 }
 [Theory][InlineData(null)][InlineData("+840901234567")][InlineData("0401234567")][InlineData("0９01234567")][InlineData("")]
 public async Task Customer_create_phone_errors_are_field_specific_before_db_or_mail(string? phone)
 {
  using var factory=new GeoApiTests.GeoFactory();using var client=factory.CreateClient();client.DefaultRequestHeaders.Authorization=new("Bearer",factory.Token(factory.Admin));
  var response=await client.PostAsJsonAsync("/api/customers",new Logistics.Contracts.Customers.CreateCustomerRequest{CustomerName="Test customer",CustomerType="INDIVIDUAL",Phone=phone,Email="test.customer@gmail.com"});
  Assert.Equal(HttpStatusCode.BadRequest,response.StatusCode);
  using var json=System.Text.Json.JsonDocument.Parse(await response.Content.ReadAsStringAsync());var errors=json.RootElement.GetProperty("errors");
  Assert.Single(errors.EnumerateObject());Assert.True(errors.TryGetProperty("Phone",out var messages));
  if(string.IsNullOrEmpty(phone))Assert.Equal("Vui lòng nhập số điện thoại khách hàng.",messages[0].GetString());
 }
 [Fact]public async Task Removed_customer_snapshot_write_endpoint_is_not_available()
 {
  using var factory=new GeoApiTests.GeoFactory();using var client=factory.CreateClient();client.DefaultRequestHeaders.Authorization=new("Bearer",factory.Token(factory.Admin));
  Assert.Equal(HttpStatusCode.NotFound,(await client.PostAsJsonAsync("/api/contracts/1/customer",new {RowVersion=1,Name="Changed",Phone="0909998888"})).StatusCode);
 }
 [Theory][InlineData("signed.pdf","application/pdf",0)]
 [InlineData("signed.pdf","application/pdf",32)][InlineData("signed.png","image/png",32)]
 [InlineData("signed.jpg","image/jpeg",32)][InlineData("signed.txt","text/plain",32)]
 [InlineData("CON.signed.pdf","application/pdf",32)][InlineData("signed.png","application/pdf",32)]
 public async Task Multipart_upload_rejects_empty_forged_or_bad_metadata_before_storage_and_transaction(string name,string mime,int size)
 {
  using var factory=new GeoApiTests.GeoFactory();using var client=factory.CreateClient();
  client.DefaultRequestHeaders.Authorization=new("Bearer",factory.Token(factory.Admin));
  using var form=new MultipartFormDataContent();form.Add(new StringContent("1"),"rowVersion");
  var file=new ByteArrayContent(new byte[size]);file.Headers.ContentType=new System.Net.Http.Headers.MediaTypeHeaderValue(mime);
  form.Add(file,"file",name);
  var response=await client.PostAsync("/api/contracts/1/evidence",form);
  Assert.Equal(HttpStatusCode.BadRequest,response.StatusCode);
 }
 [Theory][InlineData("CustomerAddress",1000)][InlineData("CustomerRepresentative",250)]
 [InlineData("IssuerName",250)][InlineData("IssuerTaxCode",30)][InlineData("LegalTerms",20000)][InlineData("Notes",4000)]
 public async Task Direct_api_rejects_oversized_terms_with_field_key_before_transaction(string field,int max)
 {
  using var factory=new GeoApiTests.GeoFactory();using var client=factory.CreateClient();
  client.DefaultRequestHeaders.Authorization=new("Bearer",factory.Token(factory.Admin));
  var terms=new ContractTermsInput();typeof(ContractTermsInput).GetProperty(field)!.SetValue(terms,new string('Á',max+1));
  var response=await client.PostAsJsonAsync("/api/contracts",new CreateContractInput(1,terms));
  Assert.Equal(HttpStatusCode.BadRequest,response.StatusCode);Assert.Contains("Terms."+field,await response.Content.ReadAsStringAsync());
 }
 [Theory][InlineData("draft")][InlineData("export")][InlineData("sign")][InlineData("reject")][InlineData("resend")][InlineData("revisions")]
 public async Task Contract_writes_require_admin_before_any_write(string action)
 {
  using var factory=new GeoApiTests.GeoFactory();using var client=factory.CreateClient();
  var path="/api/contracts/1/"+action;
  Assert.Equal(HttpStatusCode.Unauthorized,(await client.PostAsJsonAsync(path,new{})).StatusCode);
  client.DefaultRequestHeaders.Authorization=new("Bearer",factory.Token(factory.Driver));
  Assert.Equal(HttpStatusCode.Forbidden,(await client.PostAsJsonAsync(path,new{})).StatusCode);
 }
 [Theory][InlineData("090123456")][InlineData("09012345678")][InlineData("090123456789")][InlineData("090 1234567")][InlineData("０９０１２３４５６７")][InlineData("1901234567")]
 public async Task Direct_api_rejects_invalid_phone_before_transaction(string phone)
 {
  using var factory=new GeoApiTests.GeoFactory();using var client=factory.CreateClient();client.DefaultRequestHeaders.Authorization=new("Bearer",factory.Token(factory.Admin));
  var response=await client.PostAsJsonAsync("/api/contracts",new CreateContractInput(1,new(){IssuerPhone=phone}));
  Assert.Equal(HttpStatusCode.BadRequest,response.StatusCode);Assert.Contains("Terms.IssuerPhone",await response.Content.ReadAsStringAsync());
 }
 [Fact]public async Task Empty_list_is_real_inmemory_read_and_wrong_object_file_is_not_found()
 {
  using var factory=new GeoApiTests.GeoFactory();using var client=factory.CreateClient();client.DefaultRequestHeaders.Authorization=new("Bearer",factory.Token(factory.Admin));
  var page=await client.GetFromJsonAsync<ContractPage>("/api/contracts");Assert.NotNull(page);Assert.Empty(page.Items);Assert.Equal(0,page.TotalCount);
  Assert.Equal(HttpStatusCode.BadRequest,(await client.GetAsync("/api/contracts?page=0")).StatusCode);
  Assert.Equal(HttpStatusCode.NotFound,(await client.GetAsync("/api/contracts/1/files/999")).StatusCode);
 }
 [Fact]public async Task Storage_and_keyring_missing_are_explicit_unavailable_without_creating_files()
 {
  using var factory=new GeoApiTests.GeoFactory();using var scope=factory.Services.CreateScope();
  var storage=scope.ServiceProvider.GetRequiredService<IContractFileStore>();await Assert.ThrowsAsync<ContractUnavailableException>(()=>storage.PutAsync(new byte[]{1},default));
  var protector=scope.ServiceProvider.GetRequiredService<IContractEmailProtector>();Assert.Throws<ContractUnavailableException>(()=>protector.Protect("TEST"));
 }
}
