using System.Net;
using System.Text.Json.Nodes;
using Logistics.Application.Geospatial;
using Logistics.Contracts.Geospatial;
using Logistics.Domain.ValueObjects;
using Logistics.Infrastructure.Geospatial;

namespace Logistics.UnitTests.Geospatial;

public class RouteLegTests
{
    private static readonly GeoCoordinate A = new(10.77, 106.69), B = new(10.78, 106.70);
    private static JsonObject Json() => JsonNode.Parse("""
        {"code":"Ok","routes":[{"distance":12.3,"duration":5.2,"legs":[{"distance":12.3,"duration":5.2},{"distance":0,"duration":0}],
        "geometry":{"type":"LineString","coordinates":[[106.69,10.77],[106.70,10.78]]}}]}
        """)!.AsObject();

    [Theory] [InlineData(2)] [InlineData(3)]
    public async Task ProviderUsesLegsFromOneRouteResponseIncludingZeroDuplicateVisit(int pointCount)
    {
        var json = Json(); if (pointCount == 2) json["routes"]![0]!["legs"]!.AsArray().RemoveAt(1);
        var handler = new Transport(json.ToJsonString()); using var http = new HttpClient(handler) { BaseAddress = new("http://test/") };
        var result = await new OsrmRoutingService(http).CalculateAsync(pointCount == 2 ? [A, B] : [A, B, B], default);
        Assert.Equal(1, handler.Calls); Assert.Equal(pointCount - 1, result.Legs!.Count);
        Assert.Equal(12.3, result.Legs[0].DistanceMeters); Assert.Equal(5.2, result.Legs[0].DurationSeconds);
        if (pointCount == 3) Assert.Equal(new RouteLegResult(0, 0), result.Legs[1]);
        Assert.Equal(result.DistanceMeters, result.Legs.Sum(l => l.DistanceMeters));
    }

    [Theory]
    [InlineData("missing")] [InlineData("short")] [InlineData("extra")] [InlineData("null")]
    [InlineData("negative-distance")] [InlineData("negative-duration")] [InlineData("string")]
    [InlineData("infinite-distance")] [InlineData("infinite-duration")]
    [InlineData("wrong-distance-total")] [InlineData("wrong-duration-total")]
    public async Task ProviderRejectsMalformedLegsAndTotals(string variant)
    {
        var json = Json(); var route = json["routes"]![0]!; var legs = route["legs"]!.AsArray();
        switch (variant)
        {
            case "missing": route.AsObject().Remove("legs"); break;
            case "short": legs.RemoveAt(1); break;
            case "extra": legs.Add(new JsonObject { ["distance"] = 0, ["duration"] = 0 }); break;
            case "null": legs[0] = null; break;
            case "negative-distance": legs[0]!["distance"] = -1; break;
            case "negative-duration": legs[0]!["duration"] = -1; break;
            case "string": legs[0]!["distance"] = "not a number"; break;
            case "infinite-distance": legs[0]!["distance"] = JsonNode.Parse("1e309"); break;
            case "infinite-duration": legs[0]!["duration"] = JsonNode.Parse("1e309"); break;
            case "wrong-distance-total": route["distance"] = 30; break;
            case "wrong-duration-total": route["duration"] = 30; break;
        }
        using var http = new HttpClient(new Transport(json.ToJsonString())) { BaseAddress = new("http://test/") };
        var error = await Assert.ThrowsAsync<GeoProviderException>(() => new OsrmRoutingService(http).CalculateAsync([A, B, B], default));
        Assert.Equal(GeoFailure.InvalidResponse, error.Failure);
    }

    [Fact]
    public async Task ApplicationManualAndSuggestionKeepEachConfirmedRoutesOwnLegsWithoutPairCalls()
    {
        var fake = new Provider(); var stops = RouteSuggestionTests.Stops();
        var response = await new RouteSuggestionService(fake, fake, fake, new(), new()).SuggestAsync(new() { Stops = stops.ToList() }, default);
        Assert.True(response.IsImproved); Assert.Equal(2, fake.RouteCalls); Assert.Equal(1, fake.TableCalls);
        Assert.Equal(new[] { 10d, 20, 30 }, response.OriginalRoute.Legs!.Select(l => l.DistanceMeters));
        Assert.Equal(new[] { 1d, 2, 3 }, response.ProposedRoute.Legs!.Select(l => l.DistanceMeters));
        Assert.Equal(response.ProposedOrder, response.ProposedAreaChecks.Select(c => c.Id));
        fake.RouteCalls = 0;
        var manual = await new GeoApplicationService(fake, fake, fake).CalculateAsync(new() { Coordinates = stops.Select(p => p.Coordinate).ToList() }, default);
        Assert.Equal(1, fake.RouteCalls); Assert.Equal(response.OriginalRoute.Legs, manual.Legs);
    }

    private sealed class Transport(string json) : HttpMessageHandler
    { public int Calls; protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token) { Calls++; return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(json) }); } }
    private sealed class Provider : IRoutingService, IRouteCostMatrixService, IServiceAreaValidator, IGeocodingService
    {
        public int RouteCalls, TableCalls;
        public Task<RouteCalculationResult> CalculateAsync(IReadOnlyList<GeoCoordinate> points, CancellationToken token)
        { var legs = ++RouteCalls == 1 ? new[] { new RouteLegResult(10, 20), new(20, 30), new(30, 40) } : [new(1, 15), new(2, 25), new(3, 35)]; return Task.FromResult(new RouteCalculationResult(legs.Sum(l => l.DistanceMeters), legs.Sum(l => l.DurationSeconds), points) { Legs = legs }); }
        public Task<RouteCostMatrix> GetAsync(IReadOnlyList<GeoCoordinate> points, CancellationToken token)
        { TableCalls++; var m = RouteSuggestionTests.Matrix(4, 100); m.Durations[1][3] = m.Durations[3][2] = 1; return Task.FromResult(m); }
        public ServiceAreaResult Validate(GeoCoordinate p) => new(p, true, null, "2020");
        public Task<IReadOnlyList<GeocodingResult>> GeocodeAsync(string q, CancellationToken token) => throw new NotSupportedException();
    }
}
