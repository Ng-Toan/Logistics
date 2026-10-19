using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using Logistics.Application.Authentication.Abstractions;
using Logistics.Application.Geospatial;
using Logistics.Contracts.TransportRequests;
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
using Npgsql;

namespace Logistics.IntegrationTests.TransportRequests;

public sealed partial class TransportRequestPostgreSqlTests
{
    private sealed class ReviewPgFactory(string connection) : WebApplicationFactory<Program>
    {
        private Dictionary<string,string?> Configuration()=>new()
        {
            ["ConnectionStrings:DefaultConnection"]=connection,
            ["Jwt:Issuer"]="review-http-tests",["Jwt:Audience"]="review-http-tests",["Jwt:SigningKey"]="synthetic-review-http-signing-key-at-least-32-characters",
            ["Jwt:AccessTokenMinutes"]="15",["Jwt:PasswordChangeTokenMinutes"]="10",["Jwt:RefreshTokenDays"]="7",["Jwt:MaxFailedLoginAttempts"]="5",["Jwt:LockoutMinutes"]="15",
            ["Smtp:Host"]="smtp.example.invalid",["Smtp:Port"]="587",["Smtp:Username"]="synthetic",["Smtp:Password"]="synthetic-only",["Smtp:FromEmail"]="synthetic@example.invalid",["Smtp:FromName"]="Synthetic",
            ["CustomerEmailVerification:TokenLifetimeHours"]="24",["CustomerEmailVerification:VerificationUrl"]="https://example.invalid/verify"
        };
        protected override IHost CreateHost(IHostBuilder builder)
        {builder.ConfigureHostConfiguration(c=>c.AddInMemoryCollection(Configuration()));return base.CreateHost(builder);}
        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            var settings=new NpgsqlConnectionStringBuilder(connection);
            if(settings.Database?.StartsWith("test_log21_",StringComparison.Ordinal)!=true)throw new InvalidOperationException("Dedicated test database required.");
            builder.UseEnvironment("Testing");builder.ConfigureLogging(l=>l.ClearProviders());
            builder.ConfigureAppConfiguration((_,c)=>{c.Sources.Clear();c.AddInMemoryCollection(Configuration());});
            builder.ConfigureTestServices(s=>
            {
                foreach(var worker in s.Where(d=>d.ServiceType==typeof(IHostedService)&&d.ImplementationType?.Namespace?.StartsWith("Logistics.",StringComparison.Ordinal)==true).ToArray())s.Remove(worker);
                s.RemoveAll<LogisticsDbContext>();s.RemoveAll<DbContextOptions<LogisticsDbContext>>();s.RemoveAll<IDbContextOptionsConfiguration<LogisticsDbContext>>();
                s.AddDbContext<LogisticsDbContext>(o=>o.UseNpgsql(connection));
                s.RemoveAll<IServiceAreaValidator>();s.AddSingleton<IServiceAreaValidator>(new Area());
            });
        }
    }
    [Log21PostgreSqlFact]
    public async Task HttpToRealBackendAndPostgreSql_CreateConfirmSubmitApproveRejectDelete()
    {
        // Db verifies exact current_database/schema before the HTTP host can start.
        await using var guard=Db();var actor=await ReviewActor();
        using var factory=new ReviewPgFactory(Environment.GetEnvironmentVariable("LOGISTICS_LOG21_TEST_DATABASE")!);
        using var client=factory.CreateClient();
        var account=await guard.Accounts.AsNoTracking().SingleAsync(a=>a.Id==actor);
        client.DefaultRequestHeaders.Authorization=new AuthenticationHeaderValue("Bearer",factory.Services.GetRequiredService<IJwtTokenService>().CreateAccessToken(account).Token);
        async Task<TransportRequestDetailResponse> Create()
        {
            var input=Input(await Customer(),false);
            var confirmed=new List<RequestStopInput>();
            foreach(var stop in input.Stops)
            {
                using var confirmation=await client.PostAsJsonAsync("/api/transport-requests/location-confirmations",new ConfirmRequestLocationRequest{ClientKey=stop.ClientKey,Address=stop.Address,Latitude=stop.Latitude,Longitude=stop.Longitude});
                Assert.Equal(HttpStatusCode.OK,confirmation.StatusCode);
                confirmed.Add(new(){ClientKey=stop.ClientKey,StopType=stop.StopType,SequenceNumber=stop.SequenceNumber,ContactName=stop.ContactName,ContactPhone=stop.ContactPhone,Address=stop.Address,Latitude=stop.Latitude,Longitude=stop.Longitude,LocationConfirmationToken=(await confirmation.Content.ReadFromJsonAsync<RequestLocationConfirmationResponse>())!.Token});
            }
            using var response=await client.PostAsJsonAsync("/api/transport-requests",new CreateTransportRequestDraftRequest{CustomerId=input.CustomerId,Stops=confirmed,CargoLots=input.CargoLots});Assert.Equal(HttpStatusCode.Created,response.StatusCode);
            return (await response.Content.ReadFromJsonAsync<TransportRequestDetailResponse>())!;
        }
        foreach(var action in new[]{"approve","reject"})
        {
            var draft=await Create();var reopened=await client.GetFromJsonAsync<TransportRequestDetailResponse>($"/api/transport-requests/{draft.Request.Id}");Assert.All(reopened!.Stops,s=>Assert.NotNull(s.LocationConfirmedAt));
            using var submit=await client.PostAsJsonAsync($"/api/transport-requests/{draft.Request.Id}/submit",new SubmitTransportRequestRequest{RowVersion=reopened.Request.RowVersion});Assert.Equal(HttpStatusCode.OK,submit.StatusCode);
            var pending=(await submit.Content.ReadFromJsonAsync<TransportRequestDetailResponse>())!;
            using var decision=await client.PostAsJsonAsync($"/api/transport-requests/{draft.Request.Id}/{action}",new{rowVersion=pending.Request.RowVersion,reason=" Lý do tổng hợp HTTP → PG "});Assert.Equal(HttpStatusCode.OK,decision.StatusCode);
            var final=(await decision.Content.ReadFromJsonAsync<TransportRequestDetailResponse>())!;Assert.Equal(action=="approve"?"Approved":"Rejected",final.Request.Status);Assert.True(final.Request.RowVersion>pending.Request.RowVersion);
            var stored=await guard.TransportRequests.AsNoTracking().SingleAsync(r=>r.Id==draft.Request.Id);
            Assert.Equal(final.Request.RowVersion,stored.RowVersion);Assert.Equal(actor,action=="approve"?stored.ApprovedByAccountId:stored.RejectedByAccountId);
            if(action=="reject")Assert.Equal("Lý do tổng hợp HTTP → PG",stored.RejectionReason);
            Assert.False(await guard.Quotations.AnyAsync(q=>q.RequestId==stored.Id));Assert.False(await guard.Contracts.AnyAsync(q=>q.RequestId==stored.Id));Assert.False(await guard.Trips.AnyAsync(q=>q.RequestId==stored.Id));
        }
        var deleted=await Create();using var deletion=await client.DeleteAsync($"/api/transport-requests/{deleted.Request.Id}?rowVersion={deleted.Request.RowVersion}");Assert.Equal(HttpStatusCode.OK,deletion.StatusCode);
        using var missing=await client.GetAsync($"/api/transport-requests/{deleted.Request.Id}");Assert.Equal(HttpStatusCode.NotFound,missing.StatusCode);
        Assert.NotNull((await guard.TransportRequests.AsNoTracking().SingleAsync(r=>r.Id==deleted.Request.Id)).DeletedAt);Assert.Equal(deleted.Stops.Count,await guard.RequestStops.CountAsync(s=>s.RequestId==deleted.Request.Id));
    }
}
