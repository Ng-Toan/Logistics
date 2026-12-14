using Logistics.Application.Authentication.Abstractions;
using Logistics.Infrastructure.Persistence;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Logistics.IntegrationTests.Trips;

// Real HTTP middleware/controllers/JWT and PostgreSQL services. No product configuration, seeder, workers or email.
internal sealed class TripExecutionApiFactory(bool planningRoutes = false,string? storageRoot=null) : WebApplicationFactory<Program>
{
    private static readonly Dictionary<string,string?> Settings=new()
    {
        ["ConnectionStrings:DefaultConnection"]=Logistics.IntegrationTests.Support.Log31PostgreSql.ConnectionString,
        ["Jwt:Issuer"]="log31-test",["Jwt:Audience"]="log31-test",
        ["Jwt:SigningKey"]="LOG31-ONLY-SYNTHETIC-TEST-KEY-DO-NOT-DEPLOY-123456789",
        ["Jwt:AccessTokenMinutes"]="15",["Jwt:PasswordChangeTokenMinutes"]="10",["Jwt:RefreshTokenDays"]="7",
        ["Smtp:Host"]="smtp.example.invalid",["Smtp:Port"]="587",["Smtp:Username"]="fixture",
        ["Smtp:Password"]="synthetic-unused",["Smtp:FromEmail"]="fixture@example.invalid",
        ["CustomerEmailVerification:TokenLifetimeHours"]="24",
        ["CustomerEmailVerification:VerificationUrl"]="https://verification.example.invalid/customer/verify-email",
        ["QuotationDelivery:Enabled"]="false",["ContractEmail:Enabled"]="false",["Migrations:AutoMigrate"]="false"
    };
    protected override IHost CreateHost(IHostBuilder builder)
    {
        using(var verified=Logistics.IntegrationTests.Support.Log31PostgreSql.OpenVerifiedAsync().GetAwaiter().GetResult()){}
        builder.ConfigureHostConfiguration(c=>c.AddInMemoryCollection(Settings));
        return base.CreateHost(builder);
    }
    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.UseEnvironment("Testing");
        builder.ConfigureLogging(l=>l.ClearProviders());
        builder.ConfigureAppConfiguration((_,c)=>{c.Sources.Clear();c.AddInMemoryCollection(Settings);});
        builder.ConfigureTestServices(s=>
        {
            s.RemoveAll<LogisticsDbContext>();s.RemoveAll<DbContextOptions<LogisticsDbContext>>();s.RemoveAll<IDbContextOptionsConfiguration<LogisticsDbContext>>();
            s.AddDbContext<LogisticsDbContext>(o=>o.UseNpgsql(Settings["ConnectionStrings:DefaultConnection"]));
            s.RemoveAll<IHostedService>();
            if(storageRoot!=null)s.Configure<Logistics.Infrastructure.Trips.ExecutionStorageOptions>(o=>o.RootPath=storageRoot);
            s.Configure<Logistics.Application.Trips.CompanyHandoverOptions>(o=>{
                o.Latitude=10.9m;o.Longitude=106.7m;o.VerificationSource="synthetic depot fixture only";
            });
            if(planningRoutes) {
                s.RemoveAll<Logistics.Application.Geospatial.IRoutingService>();
                s.AddSingleton<Logistics.Application.Geospatial.IRoutingService>(new FixtureRoutes());
            }
        });
    }
    internal async Task<string> TokenAsync(long accountId)
    {
        await using var scope=Services.CreateAsyncScope();
        var account=await scope.ServiceProvider.GetRequiredService<LogisticsDbContext>().Accounts.AsNoTracking().SingleAsync(a=>a.Id==accountId);
        return scope.ServiceProvider.GetRequiredService<IJwtTokenService>().CreateAccessToken(account,false).Token;
    }
    private sealed class FixtureRoutes:Logistics.Application.Geospatial.IRoutingService
    {
        public Task<Logistics.Application.Geospatial.RouteCalculationResult> CalculateAsync(IReadOnlyList<Logistics.Domain.ValueObjects.GeoCoordinate> points,CancellationToken ct)
            => Task.FromResult(new Logistics.Application.Geospatial.RouteCalculationResult(1000*(points.Count-1),600*(points.Count-1),points) {
                Legs=Enumerable.Range(1,points.Count-1).Select(_=>new Logistics.Application.Geospatial.RouteLegResult(1000,600)).ToArray() });
    }
}
