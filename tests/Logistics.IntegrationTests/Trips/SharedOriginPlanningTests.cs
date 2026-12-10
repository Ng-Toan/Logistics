using Logistics.Application.Geospatial;
using Logistics.Application.TransportRequests;
using Logistics.Application.Trips;
using Logistics.Contracts.Geospatial;
using Logistics.Contracts.TransportRequests;
using Logistics.Contracts.AiAssistant;
using Logistics.Domain.ValueObjects;
using Logistics.Infrastructure.Persistence;
using Logistics.Infrastructure.Trips;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.DependencyInjection;
using System.Net;
using System.Net.Http.Json;
using Logistics.Contracts.Trips;
using Logistics.Domain.Entities;
using Logistics.Domain.Enums;
using Logistics.IntegrationTests.Geospatial;

namespace Logistics.IntegrationTests.Trips;

public sealed class SharedOriginPlanningTests
{
    [Fact]
    public async Task OrdinaryPlanningEndpointUsesTheSameDepotRouteServiceWithoutWritingStops()
    {
        var provider = new Provider();
        using var factory = new GeoApiTests.GeoFactory(configureExtra: services =>
        {
            services.AddScoped<IRoutingService>(_ => provider); services.AddScoped<IRouteCostMatrixService>(_ => provider);
            services.AddScoped<IServiceAreaValidator>(_ => provider);
            services.Configure<CompanyHandoverOptions>(o => { o.Latitude = 10; o.Longitude = 106; o.VerificationSource = "synthetic fixture"; });
        });
        using var client = factory.CreateClient();
        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<LogisticsDbContext>();
            db.TransportRequests.Add(new TransportRequest { Id = 41, CustomerId = 1, RequestCode = "ORIGIN-FIXTURE", Status = TransportRequestStatus.Draft });
            db.RequestStops.AddRange(Enumerable.Range(1, 3).Select(i => new RequestStop { Id = 50 + i, RequestId = 41,
                StopType = i < 3 ? StopType.Pickup : StopType.Delivery, SequenceNumber = i,
                Latitude = 10 + i * .01m, Longitude = 106, LocationConfirmedAt = DateTimeOffset.UtcNow }));
            db.SaveChanges();
        }
        using var denied = await client.PostAsJsonAsync("/api/transport-requests/41/planning-route-suggestion", new { });
        Assert.Equal(HttpStatusCode.Unauthorized, denied.StatusCode); Assert.Equal(0, provider.Routes);
        client.DefaultRequestHeaders.Authorization = new("Bearer", factory.Token(factory.Admin));
        using var response = await client.PostAsJsonAsync("/api/transport-requests/41/planning-route-suggestion", new { });
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var result = (await response.Content.ReadFromJsonAsync<RequestRouteSuggestion>())!;
        Assert.Equal(new long[] { 52, 51, 53 }, result.Route.ProposedOrder.Select(key => result.StopIds[key]));
        Assert.Equal("OriginAndServiceStops", result.Route.Scope); Assert.Equal(3, result.Route.ProposedRoute.DurationSeconds);
        Assert.Equal(2, provider.Routes); Assert.Equal(1, provider.Matrices);
        using var verifyScope = factory.Services.CreateScope();
        var verify = verifyScope.ServiceProvider.GetRequiredService<LogisticsDbContext>();
        Assert.Equal(new long[] { 51, 52, 53 }, verify.RequestStops.OrderBy(s => s.SequenceNumber).Select(s => s.Id));
        Assert.Empty(verify.Trips); Assert.Empty(verify.TripAssignments);
    }

    [Fact]
    public async Task MapAndAiShareOriginOrderCostsScopeAndReuseTheReferencedRoute()
    {
        // Standalone InMemory context: no host, configuration files, credentials or database connection.
        await using var db = new LogisticsDbContext(new DbContextOptionsBuilder<LogisticsDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);
        var provider = new Provider();
        var config = new CompanyHandoverOptions { Latitude = 10, Longitude = 106,
            VerificationSource = "synthetic fixture only" };
        var suggestion = new RouteSuggestionService(provider, provider, provider, new(), new(), new(config));
        var planner = new TripPlanningService(db, provider, TimeProvider.System, Options.Create(config));
        var keys = Enumerable.Range(0, 3).Select(_ => Guid.NewGuid()).ToArray();
        var start = DateTimeOffset.Parse("2030-01-07T08:00:00+07:00");
        var payload = new CreateTransportRequestDraftRequest
        {
            RequestedPickupAt = start, RequestedDeliveryAt = start.AddHours(3),
            Stops = keys.Select((key, i) => new RequestStopInput { ClientKey = key, StopType = i < 2 ? "PICKUP" : "DELIVERY",
                SequenceNumber = i + 1, Address = "Synthetic " + i, Latitude = 10 + (i + 1) * .01m, Longitude = 106,
                LocationConfirmationToken = "fixture" }).ToList(),
            CargoLots = [new() { PickupStopKey = keys[0], DeliveryStopKey = keys[2], WeightKg = 100, VolumeM3 = 1, Quantity = 1 },
                new() { PickupStopKey = keys[1], DeliveryStopKey = keys[2], WeightKg = 100, VolumeM3 = 1, Quantity = 1 }]
        };
        var map = await suggestion.SuggestAsync(new() { UseCompanyDepot = true, Stops = payload.Stops.Select(s =>
            new SuggestionStopDto(s.ClientKey, s.StopType == "PICKUP" ? "Pickup" : "Delivery",
                new() { Latitude = (double)s.Latitude!.Value, Longitude = (double)s.Longitude!.Value })).ToList() }, default);
        provider.Routes = provider.Matrices = 0;
        var ai = await planner.PreviewAiProposalAsync(payload, new Locations(), "proposal-v1", 1, new(SuggestOrder: true), [], provider, suggestion, default);
        Assert.Equal(new long[] { 2, 1, 3 }, ai.Plan.Stops.Select(s => s.StopId));
        Assert.Equal(map.ProposedOrder, ai.Plan.Stops.Select(s => keys[(int)s.StopId - 1]));
        Assert.Equal(map.ProposedRoute.DurationSeconds, ai.Assessment!.Route!.ProposedSeconds);
        Assert.Equal(map.ProposedRoute.DistanceMeters, ai.Assessment.Route.ProposedMeters);
        Assert.Equal(map.Scope, ai.Plan.Origin!.Scope);
        Assert.Equal(map.ProposedOriginLeg, ai.Plan.Origin.Leg);
        Assert.Equal(2, ai.Plan.TravelSeconds); Assert.Equal(3600, ai.Plan.HandlingSeconds);
        Assert.Equal(start, ai.Plan.StartAt); Assert.Equal(start.AddSeconds(-1), ai.Plan.Origin.RequiredDepartureAt);
        Assert.Equal(1800, ai.Plan.BufferSeconds); Assert.Equal(3, ai.Plan.Stops.Count);
        Assert.Equal(2, provider.Routes); Assert.Equal(1, provider.Matrices);
        Assert.Equal(2, ai.Assessment.RoutingCalls); Assert.Equal(1, ai.Assessment.MatrixCalls);
        Assert.Contains("đã gồm chặng xuất phát", Logistics.Infrastructure.AiAssistant.AiAssistantService.RouteScopeAnswer(ai));
        Assert.Equal(keys[0], payload.CargoLots[0].PickupStopKey); Assert.Equal(keys[1], payload.CargoLots[1].PickupStopKey);
        var trial = await planner.PreviewAiProposalAsync(payload, new Locations(), "proposal-v1", 1,
            new(StartAt: start.AddHours(1), ScenarioId: ai.Id), [], provider, suggestion, default, ai);
        Assert.Equal(ai.Plan.Stops.Select(s => s.StopId), trial.Plan.Stops.Select(s => s.StopId));
        Assert.Equal(0, trial.Assessment!.RoutingCalls); Assert.Equal(0, trial.Assessment.MatrixCalls);
        Assert.Equal(start.AddHours(1).AddSeconds(-1), trial.Plan.Origin!.RequiredDepartureAt);
        config.VerificationSource = "changed fixture evidence";
        await Assert.ThrowsAsync<Logistics.Application.Common.Exceptions.ConflictException>(() => planner.PreviewAiProposalAsync(payload,
            new Locations(), "proposal-v1", 1, new(ScenarioId: ai.Id), [], provider, suggestion, default, ai));
        // No context query/save is needed anywhere in this proposal-only path.
    }

    private sealed class Locations : IRequestLocationConfirmationService
    {
        public DateTimeOffset Validate(RequestStopInput stop) => DateTimeOffset.Parse("2026-01-01T00:00:00Z");
        public RequestLocationConfirmationResponse Confirm(ConfirmRequestLocationRequest request) => throw new NotSupportedException();
    }
    private sealed class Provider : IRoutingService, IRouteCostMatrixService, IServiceAreaValidator
    {
        public int Routes, Matrices;
        private static int Node(GeoCoordinate p) => (int)Math.Round((p.Latitude - 10) * 100);
        private static double Cost(GeoCoordinate a, GeoCoordinate b) => (Node(a), Node(b)) switch
            { (0, 2) or (2, 1) or (1, 3) => 1, _ => 50 };
        public Task<RouteCalculationResult> CalculateAsync(IReadOnlyList<GeoCoordinate> points, CancellationToken ct)
        {
            Routes++; var legs = points.Zip(points.Skip(1), (a, b) => new RouteLegResult(Cost(a, b) * 10, Cost(a, b))).ToArray();
            return Task.FromResult(new RouteCalculationResult(legs.Sum(l => l.DistanceMeters), legs.Sum(l => l.DurationSeconds), points) { Legs = legs });
        }
        public Task<RouteCostMatrix> GetAsync(IReadOnlyList<GeoCoordinate> points, CancellationToken ct)
        {
            Matrices++;
            return Task.FromResult(new RouteCostMatrix(points.Select(a => points.Select(b => (double?)Cost(a, b)).ToArray()).ToArray(),
                points.Select(a => points.Select(b => (double?)(Cost(a, b) * 10)).ToArray()).ToArray()));
        }
        public ServiceAreaResult Validate(GeoCoordinate p) => new(p, true, null, "synthetic");
    }
}
