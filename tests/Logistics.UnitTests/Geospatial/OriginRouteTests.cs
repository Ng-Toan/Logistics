using Logistics.Application.Common.Exceptions;
using Logistics.Application.Geospatial;
using Logistics.Application.Trips;
using Logistics.Contracts.Geospatial;
using Logistics.Infrastructure.AiAssistant;
using Logistics.Domain.ValueObjects;
using Logistics.Admin.Wpf.Services.Maps;

namespace Logistics.UnitTests.Geospatial;

public sealed class OriginRouteTests
{
    // Synthetic node indexes encoded as latitude offsets; no real-world route claim.
    public static CoordinateDto Coordinate(int i) => new() { Latitude = 10 + i * .01, Longitude = 106 };
    public static RouteOriginDto Origin(int i = 0) => new("Fixture", "Synthetic depot", Coordinate(i), "synthetic fixture", true);
    public static List<SuggestionStopDto> Stops() => [new(Guid.NewGuid(), "Pickup", Coordinate(1)),
        new(Guid.NewGuid(), "Pickup", Coordinate(2)), new(Guid.NewGuid(), "Delivery", Coordinate(3))];

    [Fact]
    public async Task OriginFreesFirstPickupAndDifferentOriginChangesThePreferredPickup()
    {
        var p = new Provider(); var service = Service(p); var stops = Stops();
        var depot = await service.SuggestAsync(new() { Origin = Origin(), Stops = stops }, default);
        Assert.Equal(new[] { stops[1].Id, stops[0].Id, stops[2].Id }, depot.ProposedOrder);
        Assert.Equal(3, depot.ProposedOrder.Count); Assert.Equal(3, depot.ProposedAreaChecks.Count);
        Assert.Equal(4, depot.ProposedRoute.ServiceAreaChecks.Count); Assert.Equal(3, depot.ProposedRoute.Legs!.Count);
        Assert.Equal("OriginAndServiceStops", depot.Scope); Assert.Equal(1, depot.ProposedOriginLeg!.DurationSeconds);
        Assert.Equal(3, depot.ProposedRoute.DurationSeconds); Assert.Equal(2, p.Routes); Assert.Equal(1, p.Matrices);
        GeoRouteSuggestionClient.Validate(depot, stops);
        var previous = await service.SuggestAsync(new() { Origin = Origin(4), Stops = stops }, default);
        Assert.Equal(stops.Select(s => s.Id), previous.ProposedOrder);
        Assert.NotEqual(depot.Basis, previous.Basis);
        var legacy = await service.SuggestAsync(new() { Stops = stops }, default);
        Assert.Equal(stops[0].Id, legacy.ProposedOrder[0]); Assert.Equal("ServiceStopsOnly", legacy.Scope);
    }

    [Fact]
    public async Task FixedOrderUsesSameScopeWithoutMatrixAndMissingDepotDoesNotCallProviders()
    {
        var p = new Provider(); var service = Service(p);
        var result = await service.SuggestAsync(new() { Stops = Stops(), Origin = Origin(), Optimize = false }, default);
        Assert.Equal(result.OriginalOrder, result.ProposedOrder); Assert.Equal(0, p.Matrices); Assert.Equal(1, p.Routes);
        await Assert.ThrowsAsync<BadRequestException>(() => service.SuggestAsync(new() { Stops = Stops(), UseCompanyDepot = true }, default));
        Assert.Equal(1, p.Routes);
        foreach (var origin in new[] { Origin() with { Verified = false }, Origin() with { Coordinate = null },
            Origin() with { VerificationSource = null }, Origin() with { Coordinate = new() { Latitude = 0, Longitude = 0 } },
            Origin() with { ReadyAt = DateTimeOffset.UtcNow } })
            await Assert.ThrowsAsync<BadRequestException>(() => service.SuggestAsync(new() { Stops = Stops(), Origin = origin }, default));
        Assert.Equal(1, p.Routes);
    }

    [Fact]
    public void DepotUsesTheExistingConfirmedCompanyLocationAndNeverInventsCoordinates()
    {
        var config = new CompanyHandoverOptions { Latitude = 10, Longitude = 106, VerificationSource = "fixture" };
        Assert.True(config.Verified);
        Assert.True(new CompanyDepotSource(config).Read().Verified);
        config.VerificationSource = null;
        Assert.Null(new CompanyDepotSource(config).Read().Coordinate);
    }

    [Fact]
    public void DepartureIsSeparateFromLoadingAndBufferAndReadinessAreNotInvented()
    {
        var start = DateTimeOffset.Parse("2030-01-07T08:00:00+07:00");
        var plan = TripTimeCalculator.Calculate("fixture", [(1, "Pickup", 100m), (2, "Delivery", 100m)],
            [new(1, 2, 1000, 900)], start, null, "fake");
        var attached = PlanningOriginCalculator.Attach(plan, Origin(), new(2000, 1200));
        Assert.Equal(start.AddMinutes(-20), attached.Origin!.RequiredDepartureAt);
        Assert.Equal("InsufficientData", attached.Origin.Outcome);
        Assert.Equal(start, attached.StartAt); Assert.Equal(plan.CompletionAt, attached.CompletionAt);
        Assert.Equal(900, attached.TravelSeconds); Assert.Equal(1800, attached.BufferSeconds);
        Assert.Equal(2, attached.Stops.Count); Assert.Equal(plan.HandlingSeconds, attached.HandlingSeconds);
        var ready = Origin() with { ReadyAt = start.AddMinutes(-20), ReadyAtSource = "PublishedShift" };
        Assert.Equal("Calculated", PlanningOriginCalculator.Attach(plan, ready, new(2000, 1200)).Origin!.Outcome);
        Assert.Equal("Ineligible", PlanningOriginCalculator.Attach(plan, ready with { ReadyAt = start }, new(2000, 1200)).Origin!.Outcome);
        Assert.Contains("chưa gồm", AiAssistantService.RouteScopeAnswer(null));
    }

    public static RouteSuggestionService Service(Provider p, CompanyHandoverOptions? config = null) =>
        new(p, p, p, new(), new(), config is null ? null : new(config));

    public sealed class Provider : IRoutingService, IRouteCostMatrixService, IServiceAreaValidator
    {
        public int Routes, Matrices;
        public static int Node(GeoCoordinate point) => (int)Math.Round((point.Latitude - 10) * 100);
        public static double Cost(int a, int b) => a == b ? 0 : (a, b) switch
        {
            (0, 2) or (2, 1) or (1, 3) or (4, 1) or (1, 2) or (2, 3) => 1,
            _ => 50
        };
        public Task<RouteCalculationResult> CalculateAsync(IReadOnlyList<GeoCoordinate> points, CancellationToken ct)
        {
            Routes++; var legs = points.Zip(points.Skip(1), (a, b) => new RouteLegResult(Cost(Node(a), Node(b)) * 10, Cost(Node(a), Node(b)))).ToArray();
            return Task.FromResult(new RouteCalculationResult(legs.Sum(l => l.DistanceMeters), legs.Sum(l => l.DurationSeconds), points) { Legs = legs });
        }
        public Task<RouteCostMatrix> GetAsync(IReadOnlyList<GeoCoordinate> points, CancellationToken ct)
        {
            Matrices++;
            return Task.FromResult(new RouteCostMatrix(points.Select(a => points.Select(b => (double?)Cost(Node(a), Node(b))).ToArray()).ToArray(),
                points.Select(a => points.Select(b => (double?)(Cost(Node(a), Node(b)) * 10)).ToArray()).ToArray()));
        }
        public ServiceAreaResult Validate(GeoCoordinate coordinate) => new(coordinate, true, null, "synthetic");
    }
}
