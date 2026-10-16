using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Logistics.Contracts.TransportRequests;
using Logistics.Application.Authentication.Abstractions;
using Logistics.Application.TransportRequests;
using Logistics.Infrastructure.TransportRequests;
using Logistics.Infrastructure.Persistence;
using Logistics.IntegrationTests.Geospatial;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Logistics.IntegrationTests.TransportRequests;

// Isolated InMemory factory. Invalid time must be rejected before starting a SQL transaction.
public sealed class RequestedTimeApiTests
{
    private sealed class Clock : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => DateTimeOffset.Parse("2026-10-16T03:00:00Z");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CreateAndUpdate_RejectPastTimeWithFieldErrorAndNoWrites(bool update)
    {
        using var source = new GeoApiTests.GeoFactory();
        using var factory = source.WithWebHostBuilder(builder => builder.ConfigureTestServices(services =>
        {
            // Freeze only business time; bearer token lifetime retains the real auth clock.
            services.RemoveAll<ITransportRequestWriteService>();
            services.AddScoped<ITransportRequestWriteService>(provider =>
                ActivatorUtilities.CreateInstance<TransportRequestWriteService>(provider, new Clock()));
        }));
        using var client = factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer",
            factory.Services.GetRequiredService<IJwtTokenService>().CreateAccessToken(source.Admin).Token);
        var at = DateTimeOffset.Parse("2026-10-16T02:59:00Z");
        using var response = update
            ? await client.PutAsJsonAsync("/api/transport-requests/1", new UpdateTransportRequestDraftRequest
                { CustomerId = 1, RowVersion = 0, RequestedDeliveryAt = at })
            : await client.PostAsJsonAsync("/api/transport-requests", new CreateTransportRequestDraftRequest
                { CustomerId = 1, RequestedDeliveryAt = at });
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.True(json.RootElement.GetProperty("errors").TryGetProperty("RequestedDeliveryAt", out _));
        using var scope = factory.Services.CreateScope();
        Assert.Empty(await scope.ServiceProvider.GetRequiredService<LogisticsDbContext>().TransportRequests.ToListAsync());
    }
}
