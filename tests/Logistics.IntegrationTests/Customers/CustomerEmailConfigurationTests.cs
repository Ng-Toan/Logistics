using System.Net;
using System.Net.Http.Json;
using Logistics.Application.Customers;
using Logistics.Contracts.Customers;
using Logistics.Infrastructure.Email;
using Logistics.IntegrationTests.Geospatial;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;
namespace Logistics.IntegrationTests.Customers;

// Actual HTTP/controller pipeline; only Customer persistence/email boundaries are fake.
public sealed class CustomerEmailConfigurationTests
{
 private sealed class Service(bool network=false):ICustomerService
 {
  public int Creates;
  public Task<CustomerResponse> CreateAsync(CreateCustomerRequest input,CancellationToken ct=default)
  {Creates++;return Task.FromResult(new CustomerResponse(1,"CUS-TEST",input.CustomerName,input.CustomerType,null,input.Phone!,input.Email,null,true,1,DateTimeOffset.UtcNow,DateTimeOffset.UtcNow));}
  public Task SendVerificationEmailAsync(long id,CancellationToken ct=default)=>throw (network?new IOException("SYNTHETIC PRIVATE TRANSPORT DETAIL"):new OptionsValidationException("Smtp",typeof(SmtpOptions),["SYNTHETIC PRIVATE CONFIGURATION DETAIL"]));
  public Task<IReadOnlyList<CustomerResponse>> GetListAsync(CancellationToken ct=default)=>throw new NotSupportedException();
  public Task<CustomerResponse> GetByIdAsync(long id,CancellationToken ct=default)=>throw new NotSupportedException();
  public Task<CustomerResponse> UpdateAsync(long id,UpdateCustomerRequest input,CancellationToken ct=default)=>throw new NotSupportedException();
  public Task DeactivateAsync(long id,long version,CancellationToken ct=default)=>throw new NotSupportedException();
  public Task EnsureEligibleForRequestAsync(long id,CancellationToken ct=default)=>throw new NotSupportedException();
  public Task<CustomerEmailVerificationResult> ProcessEmailVerificationAsync(CustomerEmailVerificationDecisionRequest input,CancellationToken ct=default)=>throw new NotSupportedException();
 }
 [Fact]public async Task Created_customer_is_reported_created_even_when_smtp_configuration_is_missing()
 {
  var service=new Service();using var factory=new GeoApiTests.GeoFactory();
  using var host=factory.WithWebHostBuilder(b=>b.ConfigureTestServices(s=>{s.RemoveAll<ICustomerService>();s.AddSingleton<ICustomerService>(service);}));using var client=host.CreateClient();
  client.DefaultRequestHeaders.Authorization=new("Bearer",host.Services.GetRequiredService<Logistics.Application.Authentication.Abstractions.IJwtTokenService>().CreateAccessToken(factory.Admin, false).Token);
  var response=await client.PostAsJsonAsync("/api/customers",new CreateCustomerRequest{CustomerName="Synthetic customer",CustomerType="INDIVIDUAL",Phone="0909998888",Email="test@example.invalid"});
  Assert.Equal(HttpStatusCode.Created,response.StatusCode);Assert.Equal(1,service.Creates);
  var result=await response.Content.ReadFromJsonAsync<CreateCustomerResponse>();Assert.NotNull(result);Assert.False(result.VerificationEmailSent);
  Assert.DoesNotContain("SYNTHETIC PRIVATE",await response.Content.ReadAsStringAsync());
 }
 [Theory][InlineData(false)][InlineData(true)]public async Task Verification_email_configuration_or_transport_failure_returns_unavailable_without_private_details(bool network)
 {
  using var factory=new GeoApiTests.GeoFactory();using var host=factory.WithWebHostBuilder(b=>b.ConfigureTestServices(s=>{s.RemoveAll<ICustomerService>();s.AddSingleton<ICustomerService>(new Service(network));}));using var client=host.CreateClient();
  client.DefaultRequestHeaders.Authorization=new("Bearer",host.Services.GetRequiredService<Logistics.Application.Authentication.Abstractions.IJwtTokenService>().CreateAccessToken(factory.Admin, false).Token);
  var response=await client.PostAsync("/api/customers/1/verification-email",null);
  Assert.Equal(HttpStatusCode.ServiceUnavailable,response.StatusCode);Assert.DoesNotContain("SYNTHETIC PRIVATE",await response.Content.ReadAsStringAsync());
 }
}
