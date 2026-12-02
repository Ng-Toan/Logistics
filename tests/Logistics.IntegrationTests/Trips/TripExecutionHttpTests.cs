using System.Net;
using System.Net.Http.Json;
using Logistics.Domain.Entities;
using Logistics.Domain.Enums;
using Logistics.Infrastructure.Persistence;
using Logistics.IntegrationTests.Geospatial;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.AspNetCore.TestHost;

namespace Logistics.IntegrationTests.Trips;

public sealed class TripExecutionHttpTests
{
    [Theory][InlineData("Driver")][InlineData("Staff")]
    public async Task MonitoringApiNeverGrantsNonAdminListDetailOrEvidence(string role)
    {
        using var f=new GeoApiTests.GeoFactory();
        using var enabled=f.WithWebHostBuilder(b=>b.ConfigureTestServices(s=>s.AddSingleton<Microsoft.Extensions.Options.IOptions<Logistics.Application.Staff.StaffWorkflowOptions>>(
            Microsoft.Extensions.Options.Options.Create(new Logistics.Application.Staff.StaffWorkflowOptions{Enabled=true}))));
        using var client=enabled.CreateClient();
        var account=new Account{Id=82,Role=Enum.Parse<AccountRole>(role),Status=AccountStatus.Active,MustChangePassword=false,Username="monitor-role-fixture"};
        using(var scope=enabled.Services.CreateScope()){var db=scope.ServiceProvider.GetRequiredService<LogisticsDbContext>();db.Accounts.Add(account);db.SaveChanges();}
        client.DefaultRequestHeaders.Authorization=new("Bearer",enabled.Services.GetRequiredService<Logistics.Application.Authentication.Abstractions.IJwtTokenService>().CreateAccessToken(account,false).Token);
        foreach(var path in new[]{"/api/simulation-monitoring","/api/simulation-monitoring/capability","/api/simulation-monitoring/drivers/1","/api/simulation-monitoring/drivers/1/trips/1/evidence/1"})
            Assert.Equal(HttpStatusCode.Forbidden,(await client.GetAsync(path)).StatusCode);
    }
    [Theory]
    [InlineData("Admin")]
    [InlineData("Staff")]
    public async Task SimulationJourneyIsDriverOnlyEvenWhenCalledDirectly(string role)
    {
        using var f=new GeoApiTests.GeoFactory();
        using var enabled=f.WithWebHostBuilder(b=>b.ConfigureTestServices(s=>s.AddSingleton<Microsoft.Extensions.Options.IOptions<Logistics.Application.Staff.StaffWorkflowOptions>>(
            Microsoft.Extensions.Options.Options.Create(new Logistics.Application.Staff.StaffWorkflowOptions {Enabled=true}))));
        using var client=enabled.CreateClient();
        var account=new Account {Id=72,Role=Enum.Parse<AccountRole>(role),Status=AccountStatus.Active,MustChangePassword=false,Username="simulation-role-fixture"};
        using(var scope=enabled.Services.CreateScope()){var db=scope.ServiceProvider.GetRequiredService<LogisticsDbContext>();db.Accounts.Add(account);db.SaveChanges();}
        client.DefaultRequestHeaders.Authorization=new("Bearer",enabled.Services.GetRequiredService<Logistics.Application.Authentication.Abstractions.IJwtTokenService>().CreateAccessToken(account,false).Token);
        Assert.Equal(HttpStatusCode.Forbidden,(await client.GetAsync("/api/trip-execution/1/gps-journey")).StatusCode);
    }
    [Theory]
    [InlineData("Driver",false)]
    [InlineData("Staff",false)]
    [InlineData("Driver",true)]
    [InlineData("Staff",true)]
    public async Task AssignedReplanRoutesRejectNonAdminRoles(string role,bool save)
    {
        using var f=new GeoApiTests.GeoFactory();
        using var enabled=f.WithWebHostBuilder(b=>b.ConfigureTestServices(s=>s.AddSingleton<Microsoft.Extensions.Options.IOptions<Logistics.Application.Staff.StaffWorkflowOptions>>(
            Microsoft.Extensions.Options.Options.Create(new Logistics.Application.Staff.StaffWorkflowOptions {Enabled=true}))));
        using var client=enabled.CreateClient();
        var account=new Account {Id=62,Role=Enum.Parse<AccountRole>(role),Status=AccountStatus.Active,MustChangePassword=false,Username="replan-role-fixture"};
        using(var scope=enabled.Services.CreateScope()){var db=scope.ServiceProvider.GetRequiredService<LogisticsDbContext>();db.Accounts.Add(account);db.SaveChanges();}
        client.DefaultRequestHeaders.Authorization=new("Bearer",enabled.Services.GetRequiredService<Logistics.Application.Authentication.Abstractions.IJwtTokenService>().CreateAccessToken(account,false).Token);
        using var response=save
            ? await client.PutAsJsonAsync("/api/trips/1/assigned-plan",new {rowVersion=0,assignmentId=1,basis="fixture",startAt=DateTimeOffset.UtcNow.AddDays(1),commandId=Guid.NewGuid(),previewBasis="fixture"})
            : await client.PostAsJsonAsync("/api/trips/1/assigned-plan-preview",new {startAt=DateTimeOffset.UtcNow.AddDays(1)});
        Assert.Equal(HttpStatusCode.Forbidden,response.StatusCode);
    }
    [Theory]
    [InlineData("start",false,401)]
    [InlineData("start",true,403)]
    [InlineData("confirm-handover",false,401)]
    public async Task WriteRoutesUseAuthenticationAndRolePolicy(string action,bool admin,int expected)
    {
        using var f=new GeoApiTests.GeoFactory();using var client=f.CreateClient();
        if(admin)client.DefaultRequestHeaders.Authorization=new("Bearer",f.Token(f.Admin));
        using var response=await client.PostAsJsonAsync($"/api/trip-execution/1/{action}",new {rowVersion=0,commandId=Guid.NewGuid(),items=Array.Empty<object>()});
        Assert.Equal((HttpStatusCode)expected,response.StatusCode);
    }
    [Theory]
    [InlineData("/api/trip-execution/1/confirm-handover")]
    [InlineData("/api/trip-execution/1/stops/2/arrive")]
    [InlineData("/api/trip-execution/1/stops/2/service")]
    [InlineData("/api/trip-execution/1/stops/2/result")]
    public async Task DriverCannotConfirmWarehouseOrAccessAnotherDriversTrip(string path)
    {
        using var f=new GeoApiTests.GeoFactory();using var client=f.CreateClient();
        client.DefaultRequestHeaders.Authorization=new("Bearer",f.Token(f.Driver));
        using var response=await client.PostAsJsonAsync(path,new {rowVersion=0,commandId=Guid.NewGuid(),items=Array.Empty<object>()});
        Assert.Equal(path.EndsWith("confirm-handover")?HttpStatusCode.Forbidden:HttpStatusCode.NotFound,response.StatusCode);
    }
    [Fact]
    public async Task ReadAndFileOwnershipAreEnforcedByServiceNotOnlyButtons()
    {
        using var f=new GeoApiTests.GeoFactory();using var client=f.CreateClient();
        using(var scope=f.Services.CreateScope())
        {
            var db=scope.ServiceProvider.GetRequiredService<LogisticsDbContext>();
            db.Customers.Add(new Customer{Id=31,CustomerName="Execution fixture"});
            db.TransportRequests.Add(new TransportRequest{Id=31,CustomerId=31,RequestCode="L31-REQ"});
            db.Trips.Add(new Trip{Id=31,RequestId=31,TripCode="L31-TRIP"});db.SaveChanges();
        }
        client.DefaultRequestHeaders.Authorization=new("Bearer",f.Token(f.Driver));
        Assert.Equal(HttpStatusCode.NotFound,(await client.GetAsync("/api/trip-execution/31")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound,(await client.GetAsync("/api/trip-execution/31/evidence/1")).StatusCode);
        client.DefaultRequestHeaders.Authorization=new("Bearer",f.Token(f.Admin));
        Assert.Equal(HttpStatusCode.OK,(await client.GetAsync("/api/trip-execution/31")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound,(await client.GetAsync("/api/trip-execution/31/evidence/1")).StatusCode);
    }
}
