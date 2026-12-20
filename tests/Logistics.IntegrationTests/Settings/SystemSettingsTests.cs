using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Logistics.Application.Common.Exceptions;
using Logistics.Contracts.Settings;
using Logistics.Domain.Entities;
using Logistics.Domain.Enums;
using Logistics.Infrastructure.Persistence;
using Logistics.Infrastructure.Settings;
using Logistics.IntegrationTests.Dashboard;
using Logistics.IntegrationTests.Support;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace Logistics.IntegrationTests.Settings;

public sealed class SystemSettingsTests
{
    private sealed class Reader(SystemSettingsData value) : Logistics.Application.Settings.ISystemSettingsReader {
        public Task<SystemSettingsData> ReadAsync(CancellationToken ct=default)=>Task.FromResult(value);
    }
    private static SystemSettingsService Service(LogisticsDbContext db,IMemoryCache cache)=>new(db,cache,TimeProvider.System,NullLogger<SystemSettingsService>.Instance);
    [Fact] public async Task LegacyShortEmailCanBeReadForCorrectionButCannotBeSavedAgain() {
        await using var db=InMemoryDbFactory.Create();using var cache=new MemoryCache(new MemoryCacheOptions());
        var old=new SystemSettingsData {CompanyName="Công ty đã lưu",CompanyEmail="123@gmail.com"};
        db.SystemSettings.Add(new(){Payload=JsonSerializer.Serialize(old,new JsonSerializerOptions(JsonSerializerDefaults.Web))});await db.SaveChangesAsync();
        var service=Service(db,cache);Assert.Equal(old.CompanyEmail,(await service.ReadForAdminAsync(default)).Values.CompanyEmail);
        Assert.Equal(old.CompanyName,(await service.ReadAsync()).CompanyName);
        var error=await Assert.ThrowsAsync<ValidationException>(()=>service.UpdateAsync(new(old,1),1,default));
        Assert.Contains("CompanyEmail",error.Errors.Keys);Assert.Empty(db.AuditLogs);Assert.Equal(1,(await db.SystemSettings.SingleAsync()).Version);
        var corrected=await service.UpdateAsync(new(old with {CompanyEmail="abcde@company.vn"},1),1,default);
        Assert.Equal("abcde@company.vn",corrected.Values.CompanyEmail);
    }
    [Fact] public async Task SavePersistsAllGroupsAuditsChangedNamesAndInvalidatesCache() {
        await using var db=InMemoryDbFactory.Create();db.SystemSettings.Add(new());await db.SaveChangesAsync();
        using var cache=new MemoryCache(new MemoryCacheOptions());var service=Service(db,cache);
        Assert.Equal(30,(await service.ReadAsync()).GpsUpdateIntervalSeconds);
        var input=new SystemSettingsData {CompanyName="Công ty kiểm thử",GpsUpdateIntervalSeconds=20,GpsStaleSeconds=60,DefaultDepositPercentage=35,MaxFailedLoginAttempts=3};
        var saved=await service.UpdateAsync(new(input,1),1,default);
        Assert.Equal(2,saved.Version);Assert.Equal(20,(await service.ReadAsync()).GpsUpdateIntervalSeconds);
        var audit=Assert.Single(db.AuditLogs);Assert.Equal(1,audit.ActorAccountId);Assert.Equal("SYSTEM_SETTINGS",audit.EntityType);
        var json=audit.Metadata!.RootElement.GetRawText();Assert.Contains("CompanyName",json);Assert.DoesNotContain(input.CompanyName,json);
        await service.UpdateAsync(new(input,2),1,default);Assert.Single(db.AuditLogs);
    }
    [Fact] public async Task StaleWriterCannotReplaceAnotherAdminsChanges() {
        var name=Guid.NewGuid().ToString();
        await using var db1=InMemoryDbFactory.Create(name);await using var db2=InMemoryDbFactory.Create(name);
        db1.SystemSettings.Add(new());await db1.SaveChangesAsync();
        using var cache1=new MemoryCache(new MemoryCacheOptions());using var cache2=new MemoryCache(new MemoryCacheOptions());
        var first=Service(db1,cache1);var second=Service(db2,cache2);
        await db2.SystemSettings.SingleAsync(); // Load the old version into the second context.
        await first.UpdateAsync(new(new(){CompanyName="Công ty thứ nhất"},1),1,default);
        await Assert.ThrowsAsync<ConflictException>(()=>second.UpdateAsync(new(new(){CompanyName="Công ty thứ hai"},1),2,default));
        await using var read=InMemoryDbFactory.Create(name);Assert.Contains("Công ty thứ nhất",(await Service(read,cache1).ReadForAdminAsync(default)).Values.CompanyName);
        Assert.Single(read.AuditLogs);
    }
    [Fact] public async Task InvalidUpdateDoesNotWriteAndFallbackDoesNotHideAdminLoadFailure() {
        await using var db=InMemoryDbFactory.Create();using var cache=new MemoryCache(new MemoryCacheOptions());var service=Service(db,cache);
        Assert.Equal(30,(await service.ReadAsync()).GpsUpdateIntervalSeconds);
        await Assert.ThrowsAsync<InvalidOperationException>(()=>service.ReadForAdminAsync(default));
        db.SystemSettings.Add(new());await db.SaveChangesAsync();
        await Assert.ThrowsAsync<ValidationException>(()=>service.UpdateAsync(new(new(){GpsUpdateIntervalSeconds=60,GpsStaleSeconds=90},1),1,default));
        Assert.Empty(db.AuditLogs);Assert.Equal(1,(await db.SystemSettings.SingleAsync()).Version);
        var value=await service.UpdateAsync(new(new(){GpsUpdateIntervalSeconds=60,GpsStaleSeconds=180},1),1,default);Assert.Equal(60,(await service.ReadAsync()).GpsUpdateIntervalSeconds);
    }
    [Theory][InlineData("anonymous",401)][InlineData("driver",403)][InlineData("staff",403)][InlineData("password-change",403)]
    public async Task ReadAndWriteRequireAdminSession(string role,int expected) {
        using var factory=DashboardReadServiceTests.Factory();using var client=factory.CreateClient();
        if(role=="driver")client.DefaultRequestHeaders.Authorization=new("Bearer",factory.Token(factory.Driver));
        if(role=="password-change")client.DefaultRequestHeaders.Authorization=new("Bearer",factory.Token(factory.TemporaryDriver,true));
        if(role=="staff") {
            using var scope=factory.Services.CreateScope();var db=scope.ServiceProvider.GetRequiredService<LogisticsDbContext>();
            var staff=new Account {Id=77,Username="settings-staff",Role=AccountRole.Staff,Status=AccountStatus.Active,MustChangePassword=false,PasswordHash="test-only"};db.Accounts.Add(staff);await db.SaveChangesAsync();
            client.DefaultRequestHeaders.Authorization=new("Bearer",factory.Token(staff));
        }
        Assert.Equal(expected,(int)(await client.GetAsync("/api/settings")).StatusCode);
        Assert.Equal(expected,(int)(await client.PutAsJsonAsync("/api/settings",new UpdateSystemSettingsRequest(new(),1))).StatusCode);
        Assert.Equal(expected,(int)(await client.GetAsync("/api/settings/info")).StatusCode);
    }
    [Fact] public async Task AdminCanSaveAndReadWhileInfoReturnsOnlyAllowlistedLabels() {
        using var factory=DashboardReadServiceTests.Factory();using var client=factory.CreateClient();
        client.DefaultRequestHeaders.Authorization=new("Bearer",factory.Token(factory.Admin));
        using(var scope=factory.Services.CreateScope()) { var db=scope.ServiceProvider.GetRequiredService<LogisticsDbContext>();db.SystemSettings.Add(new());await db.SaveChangesAsync(); }
        var response=await client.GetAsync("/api/settings");Assert.Equal(HttpStatusCode.OK,response.StatusCode);Assert.True(response.Headers.CacheControl?.NoStore);
        var loaded=(await response.Content.ReadFromJsonAsync<SystemSettingsResponse>())!;
        var save=await client.PutAsJsonAsync("/api/settings",new UpdateSystemSettingsRequest(loaded.Values with {DefaultDepositPercentage=40},loaded.Version));Assert.Equal(HttpStatusCode.OK,save.StatusCode);
        Assert.Equal(HttpStatusCode.Conflict,(await client.PutAsJsonAsync("/api/settings",new UpdateSystemSettingsRequest(loaded.Values,loaded.Version))).StatusCode);
        var info=await client.GetStringAsync("/api/settings/info");Assert.DoesNotContain("geo-tests-only-placeholder",info);Assert.DoesNotContain("unused.invalid",info);Assert.DoesNotContain("HashSecret",info);
        var status=JsonSerializer.Deserialize<SystemInfoResponse>(info,new JsonSerializerOptions(JsonSerializerDefaults.Web))!;
        Assert.Contains(status.Integrations,item=>item.Name=="PostgreSQL"&&item.Value=="Đã cấu hình");Assert.DoesNotContain(status.Integrations,item=>item.Value=="Sẵn sàng");
        var defaults=await client.GetStringAsync("/api/settings/defaults");Assert.DoesNotContain("maxFailedLoginAttempts",defaults);Assert.DoesNotContain("lockoutMinutes",defaults);
    }
    [Fact] public async Task AuthenticationUsesConfiguredAttemptsAndLockoutDuration() {
        using var factory=DashboardReadServiceTests.Factory();using var client=factory.CreateClient();
        using var scope=factory.Services.CreateScope();var db=scope.ServiceProvider.GetRequiredService<LogisticsDbContext>();
        db.SystemSettings.Add(new(){Payload=JsonSerializer.Serialize(new SystemSettingsData {MaxFailedLoginAttempts=3,LockoutMinutes=25},new JsonSerializerOptions(JsonSerializerDefaults.Web))});
        var account=await db.Accounts.SingleAsync(x=>x.Id==factory.Admin.Id);
        var hasher=scope.ServiceProvider.GetRequiredService<Logistics.Application.Authentication.Abstractions.IPasswordHasher>();account.PasswordHash=hasher.HashPassword(account,"TestOnly-Correct-Password!2026");await db.SaveChangesAsync();
        var auth=scope.ServiceProvider.GetRequiredService<Logistics.Application.Authentication.IAuthenticationService>();
        for(var i=0;i<3;i++) await Assert.ThrowsAsync<UnauthorizedAccessException>(()=>auth.LoginWorkspaceAsync(new(){Username=account.Username,Password="TestOnly-Wrong-Password!"},new(null,null,null)));
        Assert.Equal(3,account.FailedLoginCount);Assert.InRange(account.LockoutEndAt!.Value-DateTimeOffset.UtcNow,TimeSpan.FromMinutes(24),TimeSpan.FromMinutes(26));
        await Assert.ThrowsAsync<ForbiddenException>(()=>auth.LoginWorkspaceAsync(new(){Username=account.Username,Password="TestOnly-Correct-Password!2026"},new(null,null,null)));
    }
    [Fact] public async Task GpsAlertAndDashboardUseTheConfiguredStaleThreshold() {
        await using var db=InMemoryDbFactory.Create();var now=DateTimeOffset.UtcNow;
        var date=DateOnly.FromDateTime(now.ToOffset(TimeSpan.FromHours(7)).DateTime);
        db.Accounts.Add(new(){Id=2,Username="fixture-driver",Role=AccountRole.Driver});
        db.Drivers.Add(new(){Id=10,AccountId=2,FullName="Tài xế thử"});
        var trip=DashboardReadServiceTests.SeedTrip(db,20,now.AddHours(-1),TripStatus.InProgress);trip.ActualStartAt=now.AddHours(-1);trip.CurrentDriverId=10;
        db.GpsLocations.Add(new(){Id=1,TripId=20,DriverId=10,Latitude=10,Longitude=106,RecordedAt=now.AddSeconds(-120),ReceivedAt=now.AddSeconds(-120)});await db.SaveChangesAsync();
        var normal=new Reader(new(){GpsStaleSeconds=90});var relaxed=new Reader(new(){GpsStaleSeconds=180});
        var a=await new Logistics.Infrastructure.Notifications.OperationalAlertReader(db,settings:normal).ReadAsync(now,date,default);
        var b=await new Logistics.Infrastructure.Notifications.OperationalAlertReader(db,settings:relaxed).ReadAsync(now,date,default);
        Assert.Contains(a.Items,x=>x.Kind=="StaleGps");Assert.DoesNotContain(b.Items,x=>x.Kind=="StaleGps");
        var dashboard=await new Logistics.Infrastructure.Dashboard.DashboardInsightsReader(db,
            operations:new Logistics.Infrastructure.Notifications.OperationalAlertReader(db,settings:relaxed),settings:relaxed).ReadAsync(now,date,[20],default);
        Assert.Equal(180,Assert.Single(dashboard.LiveTrips).GpsStaleSeconds);Assert.DoesNotContain(dashboard.Alerts,x=>x.Kind=="StaleGps");
    }
}
