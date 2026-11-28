using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using Logistics.Application.Trips;
using Logistics.IntegrationTests.Geospatial;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Logistics.IntegrationTests.Trips;

public sealed class DirectAssignmentHttpTests
{
    [Fact]
    public async Task AdminAssignsDirectlyUsingAuthenticatedActorAndNoConsentPayload()
    {
        using var basis = new GeoApiTests.GeoFactory();
        var service = new AssignmentStub();
        using var factory = basis.WithWebHostBuilder(host => host.ConfigureTestServices(services =>
        {
            services.RemoveAll<IDirectAssignmentService>(); services.AddSingleton<IDirectAssignmentService>(service);
        }));
        using var client = factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", factory.Services.GetRequiredService<Logistics.Application.Authentication.Abstractions.IJwtTokenService>().CreateAccessToken(basis.Admin, false).Token);
        using var result = await client.PostAsJsonAsync("/api/trips/21/assignments", new { driverId = 7, actorId = 9999, accepted = false, rowVersion = 3, planningBasis = "test-basis", chainBasis="test-chain" });
        Assert.Equal(HttpStatusCode.OK, result.StatusCode);
        Assert.Equal((21L, 7L, basis.Admin.Id), service.LastCall);
        var body = await result.Content.ReadFromJsonAsync<System.Text.Json.JsonElement>();
        Assert.Equal("ASSIGNED", body.GetProperty("status").GetString());
        Assert.False(body.TryGetProperty("expiresAt", out _));
        Assert.False(body.TryGetProperty("offerId", out _));
    }

    private sealed class AssignmentStub : IDirectAssignmentService
    {
        public (long, long, long)? LastCall { get; private set; }
        public Task<long> AssignAsync(long tripId, long driverId, long actorId, CancellationToken cancellationToken)
        { LastCall = (tripId, driverId, actorId); return Task.FromResult(1L); }
        public Task<long> AssignAsync(long tripId, long driverId, long actorId, long rowVersion, string basis, CancellationToken token)
        {
            Assert.Equal(3,rowVersion); Assert.Equal("test-basis",basis);
            return AssignAsync(tripId,driverId,actorId,token);
        }
    }
}
