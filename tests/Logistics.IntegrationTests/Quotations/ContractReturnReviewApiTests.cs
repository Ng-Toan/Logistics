using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Logistics.Application.Authentication.Abstractions;
using Logistics.Application.Common.Exceptions;
using Logistics.Application.Quotations;
using Logistics.Application.Staff;
using Logistics.Contracts.Contracts;
using Logistics.Contracts.Quotations;
using Logistics.IntegrationTests.Geospatial;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Logistics.IntegrationTests.Quotations;

// HTTP auth and validation with fake command/review services; no database writes or mail.
public sealed class ContractReturnReviewApiTests
{
 private sealed class Commands : IQuotationCommandRunner
 {
  public int Calls;
  public Task<T> RunAsync<T>(long actor,string method,string path,string? key,object input,Func<long,Task<T>> execute,CancellationToken ct)
  {Calls++;return execute(1);}
 }
 private sealed class Review : IInternalReviewService
 {
  public int Calls;public string? Reason;
  public Task<QuotationDetailResponse> ReviewQuotationAsync(long id,long version,InternalReviewAction action,string? reason,CancellationToken ct)=>throw new NotSupportedException();
  public Task<ContractDetail> ReviewContractAsync(long id,long version,InternalReviewAction action,string? reason,CancellationToken ct)
  {Calls++;Reason=reason;throw new ConflictException("Fixture conflict; no database write.");}
 }
 [Theory][InlineData(null,false)][InlineData("",false)][InlineData(" \t\n",false)]
 [InlineData("123123",false)][InlineData("١٢٣٤٥",false)][InlineData("--- !!!",false)][InlineData("😀😀",false)]
 [InlineData("  Bổ sung địa chỉ 25  ",true)][InlineData("Thiếu\nđiều khoản",true)][InlineData("Á",true)]
 public async Task Direct_requests_require_letters_before_command_execution(string? reason,bool valid)=>await Check(reason,valid);
 [Theory][InlineData(4000,true)][InlineData(4001,false)]
 public async Task Existing_length_limit_is_preserved(int length,bool valid)=>await Check(new string('Á',length),valid);
 private static async Task Check(string? reason,bool valid)
 {
  using var root=new GeoApiTests.GeoFactory();var commands=new Commands();var review=new Review();
  using var factory=root.WithWebHostBuilder(b=>b.ConfigureTestServices(s=>
  {
   s.RemoveAll<IQuotationCommandRunner>();s.AddSingleton<IQuotationCommandRunner>(commands);
   s.RemoveAll<IInternalReviewService>();s.AddSingleton<IInternalReviewService>(review);
  }));
  using var client=factory.CreateClient();client.DefaultRequestHeaders.Authorization=new("Bearer",
   factory.Services.GetRequiredService<IJwtTokenService>().CreateAccessToken(root.Admin).Token);
  client.DefaultRequestHeaders.Add("Idempotency-Key",Guid.NewGuid().ToString("N"));
  using var response=await client.PostAsJsonAsync("/api/contracts/1/internal-review/return",new{rowVersion=8,reason});
  Assert.Equal(valid?HttpStatusCode.Conflict:HttpStatusCode.BadRequest,response.StatusCode);
  Assert.Equal(valid?1:0,commands.Calls);Assert.Equal(valid?1:0,review.Calls);
  if(valid)Assert.Equal(reason!.Trim(),review.Reason);
  else
  {
   using var json=JsonDocument.Parse(await response.Content.ReadAsStringAsync());
   Assert.True(json.RootElement.GetProperty("errors").TryGetProperty("Reason",out _));
  }
 }
 [Fact]public async Task Route_requires_admin()
 {
  using var root=new GeoApiTests.GeoFactory();using var client=root.CreateClient();
  const string path="/api/contracts/1/internal-review/return";
  using var anonymous=await client.PostAsJsonAsync(path,new{rowVersion=8,reason="Kiểm tra địa chỉ"});
  Assert.Equal(HttpStatusCode.Unauthorized,anonymous.StatusCode);
  client.DefaultRequestHeaders.Authorization=new("Bearer",root.Token(root.Driver));
  using var driver=await client.PostAsJsonAsync(path,new{rowVersion=8,reason="Kiểm tra địa chỉ"});Assert.Equal(HttpStatusCode.Forbidden,driver.StatusCode);
 }
}
