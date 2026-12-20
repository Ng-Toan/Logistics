using Logistics.Application.Customers;
using Logistics.Contracts.Customers;
using Logistics.Infrastructure.Email;
using Logistics.IntegrationTests.Geospatial;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;
using System.Net.Http.Json;
using System.Net;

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
  var response=await client.PostAsJsonAsync("/api/customers",new CreateCustomerRequest{CustomerName="Synthetic customer",CustomerType="INDIVIDUAL",Phone="0909998888",Email="tester@gmail.com"});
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

public sealed class CustomerInputHttpTests
{
    private sealed class Service : ICustomerService
    {
        public int Writes, VerificationCalls;
        private static CustomerResponse Row(string name, string type, string? tax, string? phone, string email) =>
            new(42, "CUS000042", name, type, tax, phone!, email, null, true, 1, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow);
        public Task<CustomerResponse> CreateAsync(CreateCustomerRequest r, CancellationToken ct = default)
        { Writes++; return Task.FromResult(Row(r.CustomerName, r.CustomerType, r.TaxCode, r.Phone, r.Email)); }
        public Task<CustomerResponse> UpdateAsync(long id, UpdateCustomerRequest r, CancellationToken ct = default)
        { Writes++; return Task.FromResult(Row(r.CustomerName, r.CustomerType, r.TaxCode, r.Phone, r.Email)); }
        public Task SendVerificationEmailAsync(long id, CancellationToken ct = default) { VerificationCalls++; return Task.CompletedTask; }
        public Task<IReadOnlyList<CustomerResponse>> GetListAsync(CancellationToken ct = default) => throw new NotSupportedException();
        public Task<CustomerResponse> GetByIdAsync(long id, CancellationToken ct = default) => throw new NotSupportedException();
        public Task DeactivateAsync(long id, long version, CancellationToken ct = default) => throw new NotSupportedException();
        public Task EnsureEligibleForRequestAsync(long id, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<CustomerEmailVerificationResult> ProcessEmailVerificationAsync(CustomerEmailVerificationDecisionRequest r, CancellationToken ct = default) => throw new NotSupportedException();
    }
    private static GeoApiTests.GeoFactory Factory(Service service) => new(configureExtra: services =>
    {
        services.RemoveAll<IHostedService>(); services.RemoveAll<ICustomerService>();
        services.AddSingleton<ICustomerService>(service);
    });

    [Theory]
    [InlineData(false, "CustomerName", "123")]
    [InlineData(true, "CustomerName", "123")]
    [InlineData(false, "CustomerName", "---")]
    [InlineData(true, "Email", "a@@outlook.com")]
    [InlineData(false, "Email", "a b@company.vn")]
    [InlineData(false, "Email", "a@@outlook.com")]
    [InlineData(false, "Email", "")]
    [InlineData(true, "Email", "")]
    [InlineData(false, "Email", "invalid")]
    [InlineData(false, "Email", "b@gmail.com")]
    [InlineData(true, "Email", "b@gmail.com")]
    [InlineData(false, "Email", "123@gmail.com")]
    [InlineData(true, "Email", "abcd@company.vn")]
    [InlineData(false, "Phone", "0101234567")]
    [InlineData(false, "Phone", "0000000000")]
    [InlineData(false, "Phone", "0401234567")]
    [InlineData(false, "TaxCode", "123")]
    [InlineData(true, "TaxCode", "abc4567890")]
    public async Task InvalidCreateOrUpdateIsRejectedBeforeCustomerOrEmailSideEffects(bool update, string field, string value)
    {
        var service = new Service(); using var factory = Factory(service); using var client = factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new("Bearer", factory.Token(factory.Admin));
        var name = field == "CustomerName" ? value : "Khách hàng 123";
        var email = field == "Email" ? value : "abcde@gmail.com";
        var phone = field == "Phone" ? value : "0901234567";
        var type = field == "TaxCode" ? "BUSINESS" : "INDIVIDUAL";
        var tax = field == "TaxCode" ? value : null;
        using var response = update
            ? await client.PutAsJsonAsync("/api/customers/42", new UpdateCustomerRequest { CustomerName = name, Email = email, Phone = phone, CustomerType = type, TaxCode = tax, RowVersion = 1 })
            : await client.PostAsJsonAsync("/api/customers", new CreateCustomerRequest { CustomerName = name, Email = email, Phone = phone, CustomerType = type, TaxCode = tax });
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        using var json = System.Text.Json.JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var errors = json.RootElement.GetProperty("errors");
        Assert.True(errors.TryGetProperty(field, out var messages)); Assert.NotEqual(0, messages.GetArrayLength());
        if (field == "Email" && value.Length == 0) Assert.Contains("Vui lòng nhập email khách hàng.", messages.ToString());
        Assert.Equal(0, service.Writes); Assert.Equal(0, service.VerificationCalls);
    }

    [Theory]
    [InlineData(true, "contact@company.vn", "0901234567")]
    [InlineData(false, "abcde@outlook.com", "0901234567")]
    [InlineData(false, "abcde@gmail.com", "+84901234567")]
    [InlineData(true, "abc12@gmail.com", "+84 901 234 567")]
    [InlineData(false, "ten.ban+test@gmail.com", "0901234567")]
    [InlineData(false, "abcde@gmail.com", "090-1234567")]
    public async Task GmailAndInternationalVietnamPhoneReachOnlyTheFakeBoundary(bool update, string email, string phone)
    {
        var service = new Service(); using var factory = Factory(service); using var client = factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new("Bearer", factory.Token(factory.Admin));
        using var response = update
            ? await client.PutAsJsonAsync("/api/customers/42", new UpdateCustomerRequest { CustomerName = "Công ty 123", Email = email, Phone = phone, CustomerType = "BUSINESS", TaxCode = "1234567890", RowVersion = 1 })
            : await client.PostAsJsonAsync("/api/customers", new CreateCustomerRequest { CustomerName = "Công ty 123", Email = email, Phone = phone, CustomerType = "BUSINESS", TaxCode = "1234567890" });
        Assert.Equal(update ? HttpStatusCode.OK : HttpStatusCode.Created, response.StatusCode);
        Assert.Equal(1, service.Writes);
    }
}
