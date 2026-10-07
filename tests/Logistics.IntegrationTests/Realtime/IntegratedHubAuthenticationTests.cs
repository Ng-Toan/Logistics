using System.IdentityModel.Tokens.Jwt;
using System.Net;
using System.Security.Claims;
using Logistics.Application.Authentication;
using Logistics.Domain.Enums;
using Logistics.Infrastructure.Persistence;
using Logistics.IntegrationTests.Geospatial;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Connections;
using Microsoft.AspNetCore.SignalR.Client;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Logistics.IntegrationTests.Realtime;

// Exercise Program's actual JWT callbacks and hub using the isolated DB/config/email fixture.
public sealed class IntegratedHubAuthenticationTests
{
    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task ValidAccountQueryToken_ConnectsAndReadsAccountId(bool driver, bool subOnly)
    {
        using var factory = new GeoApiTests.GeoFactory();
        var token = factory.Token(driver ? factory.Driver : factory.Admin);
        if (subOnly)
            token = GeoApiTests.RewriteToken(token, claims => claims.Where(claim => claim.Type != ClaimTypes.NameIdentifier));
        await using var connection = new HubConnectionBuilder()
            .WithUrl("http://localhost/hubs/logistics?access_token=" + Uri.EscapeDataString(token), options =>
            {
                options.Transports = HttpTransportType.LongPolling;
                options.HttpMessageHandlerFactory = _ => factory.Server.CreateHandler();
            }).Build();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await connection.StartAsync(deadline.Token);
        Assert.Equal(HubConnectionState.Connected, connection.State);
        // Reads AccountId in the actual hub without changing trips, assignments or GPS.
        await connection.InvokeAsync("LeaveTrip", 123L, deadline.Token);
    }

    [Theory]
    [InlineData("missing-token", 401)]
    [InlineData("malformed", 401)]
    [InlineData("missing-id", 401)]
    [InlineData("wrong-stamp", 401)]
    [InlineData("locked", 401)]
    [InlineData("missing-account", 401)]
    [InlineData("wrong-signature", 401)]
    [InlineData("expired", 401)]
    [InlineData("temporary-access", 401)]
    [InlineData("temporary-password-change", 403)]
    public async Task InvalidOrRestrictedQueryToken_CannotNegotiate(string scenario, int expected)
    {
        using var factory = new GeoApiTests.GeoFactory();
        var valid = factory.Token(factory.Admin);
        string? token = scenario switch
        {
            "missing-token" => null,
            "malformed" => "invalid-jwt",
            "missing-id" => GeoApiTests.RewriteToken(valid, claims => claims.Where(claim =>
                claim.Type != ClaimTypes.NameIdentifier && claim.Type != JwtRegisteredClaimNames.Sub)),
            "wrong-stamp" => GeoApiTests.RewriteToken(valid, claims => claims.Select(claim =>
                claim.Type == AccountCredentialStamp.ClaimType ? new Claim(claim.Type, "wrong-stamp") : claim)),
            "wrong-signature" => GeoApiTests.RewriteToken(valid, claims => claims, signingKey: new string('x', 48)),
            "expired" => GeoApiTests.RewriteToken(valid, claims => claims, expires: DateTime.UtcNow.AddMinutes(-1)),
            "temporary-access" => factory.Token(factory.TemporaryDriver),
            "temporary-password-change" => factory.Token(factory.TemporaryDriver, passwordChangeOnly: true),
            _ => valid
        };
        if (scenario is "locked" or "missing-account")
        {
            using var scope = factory.Services.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<LogisticsDbContext>();
            var account = await db.Accounts.SingleAsync(account => account.Id == factory.Admin.Id);
            if (scenario == "locked") account.Status = AccountStatus.Locked;
            else db.Accounts.Remove(account);
            await db.SaveChangesAsync();
        }
        using var client = factory.CreateClient();
        var query = token is null ? "" : "&access_token=" + Uri.EscapeDataString(token);
        using var response = await client.PostAsync("/hubs/logistics/negotiate?negotiateVersion=1" + query, null);
        Assert.Equal((HttpStatusCode)expected, response.StatusCode);
    }

    [Fact]
    public async Task QueryToken_DoesNotAuthenticateGeoHttpApi()
    {
        using var factory = new GeoApiTests.GeoFactory();
        using var client = factory.CreateClient();
        using var response = await client.PostAsync("/api/geo/geocode?access_token=" + Uri.EscapeDataString(factory.Token(factory.Admin)),
            new StringContent("{\"address\":\"test\"}", System.Text.Encoding.UTF8, "application/json"));
        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        Assert.Equal(0, factory.Providers.Calls);
    }

    [Theory]
    [InlineData("/hubs/logistics", true)]
    [InlineData("/hubs/logistics/negotiate", true)]
    [InlineData("/hubs/logistics-other", false)]
    [InlineData("/hubs/logistics/arbitrary", false)]
    [InlineData("/api/geo/geocode", false)]
    public async Task MessageCallback_RestrictsQueryTokenToHubEndpoints(string path, bool accepted)
    {
        using var factory = new GeoApiTests.GeoFactory();
        var options = factory.Services.GetRequiredService<IOptionsMonitor<JwtBearerOptions>>().Get("Bearer");
        var http = new DefaultHttpContext();
        http.Request.Path = path;
        http.Request.QueryString = new QueryString("?access_token=test-query-token");
        var context = new MessageReceivedContext(http, new AuthenticationScheme("Bearer", null, typeof(JwtBearerHandler)), options);
        await options.Events.OnMessageReceived(context);
        Assert.Equal(accepted ? "test-query-token" : null, context.Token);
    }
}
