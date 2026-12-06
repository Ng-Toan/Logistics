using System.Net;
using System.Net.Http.Json;
using Logistics.Domain.Entities;
using Logistics.Domain.Enums;
using Logistics.Infrastructure.Persistence;
using Logistics.IntegrationTests.Geospatial;
using Microsoft.Extensions.DependencyInjection;

namespace Logistics.IntegrationTests.AiAssistant;

public sealed class AiAuthorizationTests
{
    [Fact]
    public async Task RealApiAuthenticationRejectsAnonymousDriverStaffAndLockedAdmin()
    {
        using var factory = new GeoApiTests.GeoFactory(); using var client = factory.CreateClient();
        var staff = new Account { Id = 100, Username = "ai-staff-fixture", PasswordHash = new string('x', 60),
            Role = AccountRole.Staff, Status = AccountStatus.Active, MustChangePassword = false };
        using (var scope = factory.Services.CreateScope())
        { var db = scope.ServiceProvider.GetRequiredService<LogisticsDbContext>(); db.Accounts.Add(staff); db.SaveChanges(); }
        var urls = new[] { "api/ai-assistant/capability", "api/ai-assistant/conversations", "api/ai-assistant/conversations/" + Guid.NewGuid() };
        foreach (var url in urls)
        {
            client.DefaultRequestHeaders.Authorization = null;
            Assert.Equal(HttpStatusCode.Unauthorized, (await client.GetAsync(url)).StatusCode);
            client.DefaultRequestHeaders.Authorization = new("Bearer", factory.Token(factory.Driver));
            Assert.Equal(HttpStatusCode.Forbidden, (await client.GetAsync(url)).StatusCode);
            client.DefaultRequestHeaders.Authorization = new("Bearer", factory.Token(staff));
            Assert.Contains((await client.GetAsync(url)).StatusCode, new[] { HttpStatusCode.Unauthorized, HttpStatusCode.Forbidden });
        }
        var token = factory.Token(factory.Admin);
        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<LogisticsDbContext>();
            var admin = await db.Accounts.FindAsync(factory.Admin.Id); admin!.Status = AccountStatus.Locked; await db.SaveChangesAsync();
        }
        client.DefaultRequestHeaders.Authorization = new("Bearer", token);
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.GetAsync(urls[0])).StatusCode);
    }
    [Fact]
    public async Task DefaultDisabledCapabilityStillAllowsManualApiStartup()
    {
        using var factory = new GeoApiTests.GeoFactory(); using var client = factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new("Bearer", factory.Token(factory.Admin));
        var capability = await client.GetFromJsonAsync<Logistics.Contracts.AiAssistant.AiCapability>("api/ai-assistant/capability");
        Assert.False(capability!.Enabled);
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("api/auth/me")).StatusCode);
    }
}
