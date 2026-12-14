using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Logistics.Application.Abstractions.Drivers;
using Logistics.Application.Authentication.Abstractions;
using Logistics.Contracts.Drivers;
using Logistics.IntegrationTests.Geospatial;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Logistics.IntegrationTests.Drivers;

// DTO validation and HTTP authorization only; the service is fake and never writes data.
public sealed class DriverInputHttpTests
{
 private static CreateDriverRequest Valid()=>new(){FullName="Nguyễn Văn An",Phone="+84901234567",Email="driver@example.invalid",LicenseNumber="123456789012",LicenseExpiresAt=DriverProfileValidation.Today(TimeProvider.System).AddYears(1),TemporaryPassword="SyntheticOnlyPassword12!",VehicleTypeId=10};
 private sealed class Service : IDriverManagementService
 {
  public int Writes;
  private static DriverDetailResponse Detail()=>new(1,"DRV000001",2,"driver@example.invalid","ACTIVE",true,null,"Nguyễn Văn An","0901234567","driver@example.invalid","123456789012",DateOnly.MaxValue,"ACTIVE",null,null,null,null,null,false,DateTimeOffset.MinValue,DateTimeOffset.MinValue);
  public Task<DriverCreatedResponse> CreateDriverAsync(CreateDriverRequest request,long actor,CancellationToken ct=default){Writes++;return Task.FromResult(new DriverCreatedResponse(Detail()));}
  public Task<DriverDetailResponse> UpdateDriverAsync(long id,UpdateDriverRequest request,long actor,CancellationToken ct=default){Writes++;return Task.FromResult(Detail());}
  public Task<IReadOnlyList<DriverListItemResponse>> GetDriversAsync(string? s,string? a,string? e,long? v,CancellationToken ct=default)=>throw new NotSupportedException();
  public Task<DriverDetailResponse> GetDriverAsync(long id,CancellationToken ct=default)=>Task.FromResult(Detail());
  public Task<MyDriverProfileResponse> GetMyProfileAsync(long id,CancellationToken ct=default)=>throw new NotSupportedException();
  public Task<DriverAccountActionResponse> LockDriverAccountAsync(long id,LockDriverAccountRequest r,long a,CancellationToken ct=default){Writes++;return Task.FromResult(new DriverAccountActionResponse(Detail(),null));}
  public Task<DriverAccountActionResponse> UnlockDriverAccountAsync(long id,UnlockDriverAccountRequest r,long a,CancellationToken ct=default){Writes++;return Task.FromResult(new DriverAccountActionResponse(Detail(),null));}
  public Task<IReadOnlyList<VehicleTypeOptionResponse>> GetVehicleTypeOptionsAsync(CancellationToken ct=default)=>throw new NotSupportedException();
 }
 [Theory][InlineData("123123",false)][InlineData("",false)][InlineData("---",false)][InlineData("Kiểm tra tài khoản 2026",true)]
 public async Task Lock_and_unlock_require_letter_containing_reason_before_service(string reason,bool valid)
 {
  using var root=new GeoApiTests.GeoFactory();var service=new Service();
  using var factory=root.WithWebHostBuilder(b=>b.ConfigureTestServices(s=>{s.RemoveAll<IDriverManagementService>();s.AddSingleton<IDriverManagementService>(service);}));
  using var client=factory.CreateClient();client.DefaultRequestHeaders.Authorization=new("Bearer",factory.Services.GetRequiredService<IJwtTokenService>().CreateAccessToken(root.Admin).Token);
  foreach(var action in new[]{"lock","unlock"})
  {
   using var response=await client.PostAsJsonAsync("/api/drivers/1/"+action,new{reason});
   Assert.Equal(valid?HttpStatusCode.OK:HttpStatusCode.BadRequest,response.StatusCode);
   if(!valid)Assert.Contains("Reason",await response.Content.ReadAsStringAsync());
  }
  Assert.Equal(valid?2:0,service.Writes);
 }
 [Theory][InlineData("FullName","123123")][InlineData("FullName","A")][InlineData("Phone","123123123")]
 [InlineData("Phone","+44901234567")][InlineData("Email","a@gmail.com")][InlineData("Email","abcd@example.invalid")]
 [InlineData("LicenseNumber","123123")][InlineData("LicenseNumber","12345678901A")]
 public async Task Create_and_update_reject_invalid_profile_before_service(string field,string value)
 {
  using var root=new GeoApiTests.GeoFactory();var service=new Service();
  using var factory=root.WithWebHostBuilder(b=>b.ConfigureTestServices(s=>{s.RemoveAll<IDriverManagementService>();s.AddSingleton<IDriverManagementService>(service);}));
  using var client=factory.CreateClient();client.DefaultRequestHeaders.Authorization=new("Bearer",factory.Services.GetRequiredService<IJwtTokenService>().CreateAccessToken(root.Admin).Token);
  var create=Valid();typeof(CreateDriverRequest).GetProperty(field)!.SetValue(create,value);
  var update=new UpdateDriverRequest{FullName=create.FullName,Phone=create.Phone,Email=create.Email,LicenseNumber=create.LicenseNumber,LicenseExpiresAt=create.LicenseExpiresAt};
  using var created=await client.PostAsJsonAsync("/api/drivers",create);using var updated=await client.PutAsJsonAsync("/api/drivers/1",update);
  foreach(var response in new[]{created,updated})
  {
   Assert.Equal(HttpStatusCode.BadRequest,response.StatusCode);using var body=JsonDocument.Parse(await response.Content.ReadAsStringAsync());
   Assert.True(body.RootElement.GetProperty("errors").TryGetProperty(field,out _));
  }
  Assert.Equal(0,service.Writes);
 }
 [Theory][InlineData(null)][InlineData(0L)][InlineData(-1L)]
 public async Task New_driver_requires_vehicle_before_service(long? vehicleId)
 {
  using var root=new GeoApiTests.GeoFactory();var service=new Service();
  using var factory=root.WithWebHostBuilder(b=>b.ConfigureTestServices(s=>{s.RemoveAll<IDriverManagementService>();s.AddSingleton<IDriverManagementService>(service);}));
  using var client=factory.CreateClient();client.DefaultRequestHeaders.Authorization=new("Bearer",factory.Services.GetRequiredService<IJwtTokenService>().CreateAccessToken(root.Admin).Token);
  var request=Valid();typeof(CreateDriverRequest).GetProperty("VehicleTypeId")!.SetValue(request,vehicleId);
  using var response=await client.PostAsJsonAsync("/api/drivers",request);
  Assert.Equal(HttpStatusCode.BadRequest,response.StatusCode);Assert.Equal(0,service.Writes);
  using var body=JsonDocument.Parse(await response.Content.ReadAsStringAsync());Assert.True(body.RootElement.GetProperty("errors").TryGetProperty("VehicleTypeId",out _));
 }
 [Fact]public async Task New_driver_cannot_use_past_expiry()
 {
  using var root=new GeoApiTests.GeoFactory();var service=new Service();
  using var factory=root.WithWebHostBuilder(b=>b.ConfigureTestServices(s=>{s.RemoveAll<IDriverManagementService>();s.AddSingleton<IDriverManagementService>(service);}));
  using var client=factory.CreateClient();client.DefaultRequestHeaders.Authorization=new("Bearer",factory.Services.GetRequiredService<IJwtTokenService>().CreateAccessToken(root.Admin).Token);
  var request=Valid();typeof(CreateDriverRequest).GetProperty("LicenseExpiresAt")!.SetValue(request,new DateOnly(2000,1,1));
  using var response=await client.PostAsJsonAsync("/api/drivers",request);Assert.Equal(HttpStatusCode.BadRequest,response.StatusCode);Assert.Equal(0,service.Writes);
  Assert.Contains("LicenseExpiresAt",await response.Content.ReadAsStringAsync());
 }
 [Fact]public async Task Valid_vietnam_phone_and_email_reach_service()
 {
  using var root=new GeoApiTests.GeoFactory();var service=new Service();
  using var factory=root.WithWebHostBuilder(b=>b.ConfigureTestServices(s=>{s.RemoveAll<IDriverManagementService>();s.AddSingleton<IDriverManagementService>(service);}));
  using var client=factory.CreateClient();client.DefaultRequestHeaders.Authorization=new("Bearer",factory.Services.GetRequiredService<IJwtTokenService>().CreateAccessToken(root.Admin).Token);
  using var response=await client.PostAsJsonAsync("/api/drivers",Valid());Assert.Equal(HttpStatusCode.Created,response.StatusCode);Assert.Equal(1,service.Writes);
 }
}
