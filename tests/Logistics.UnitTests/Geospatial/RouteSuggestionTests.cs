using System.Net;
using System.Text.Json;
using Logistics.Application.Common.Exceptions;
using Logistics.Application.Geospatial;
using Logistics.Contracts.Geospatial;
using Logistics.Domain.ValueObjects;
using Logistics.Infrastructure.Geospatial;

namespace Logistics.UnitTests.Geospatial;

public class RouteSuggestionTests
{
    internal static SuggestionStopDto[] Stops(int count = 4, int pickupCount = 2) => Enumerable.Range(0, count)
        .Select(i => new SuggestionStopDto(Guid.NewGuid(), i < pickupCount ? "Pickup" : "Delivery", new() { Latitude = 10.77 + i * .001, Longitude = 106.69 + i * .001 })).ToArray();
    internal static RouteCostMatrix Matrix(int n, double value = 20) => new(
        Enumerable.Range(0, n).Select(i => Enumerable.Range(0, n).Select(j => (double?)(i == j ? 0 : value)).ToArray()).ToArray(),
        Enumerable.Range(0, n).Select(i => Enumerable.Range(0, n).Select(j => (double?)(i == j ? 0 : value * 10)).ToArray()).ToArray());
    private static double Cost(RouteCostMatrix m, int[] path, bool distance = false) => Enumerable.Range(1, path.Length - 1)
        .Sum(i => (distance ? m.Distances : m.Durations)[path[i - 1]][path[i]] ?? double.PositiveInfinity);

    [Fact]
    public void ExactSolverIncludesConnectorAndDirectedCosts()
    {
        var m = Matrix(5, 100);
        void Edge(int a, int b, double s) { m.Durations[a][b] = s; m.Distances[a][b] = s * 10; }
        Edge(0, 1, 1); Edge(1, 2, 1); Edge(0, 2, 4); Edge(2, 1, 4); Edge(1, 4, 1); Edge(4, 3, 1);
        var order = new PrecedenceRouteSolver().Solve(m, 3, TimeSpan.FromSeconds(2), default);
        Assert.Equal(new[] { 0, 2, 1, 4, 3 }, order); Assert.Equal(10, Cost(m, order));
    }

    [Fact]
    public void ExactDpMatchesIndependentExhaustiveOracleForSmallDirectedSparseGraphs()
    {
        static IEnumerable<int[]> Permute(int[] values)
        {
            if (values.Length == 0) { yield return []; yield break; }
            foreach (var item in values) foreach (var rest in Permute(values.Where(v => v != item).ToArray())) yield return new[] { item }.Concat(rest).ToArray();
        }
        var random = new Random(20261006);
        for (var trial = 0; trial < 20; trial++)
        {
            var m = Matrix(7);
            for (var i = 0; i < 7; i++) for (var j = 0; j < 7; j++)
            {
                var unavailable = i != j && random.Next(6) == 0;
                m.Durations[i][j] = unavailable ? null : random.Next(1, 20);
                m.Distances[i][j] = unavailable ? null : random.Next(10, 200);
            }
            var paths = from p in Permute([1, 2]) from d in Permute([3, 4, 5, 6]) select new[] { 0 }.Concat(p).Concat(d).ToArray();
            var oracle = paths.OrderBy(p => Cost(m, p)).ThenBy(p => Cost(m, p, true)).First();
            var actual = new PrecedenceRouteSolver().Solve(m, 3, TimeSpan.FromSeconds(2), default);
            Assert.Equal(Cost(m, oracle), Cost(m, actual)); Assert.Equal(Cost(m, oracle, true), Cost(m, actual, true));
            Assert.Equal(0, actual[0]); Assert.All(actual.Take(3), i => Assert.True(i < 3)); Assert.Equal(7, actual.Distinct().Count());
        }
    }

    [Fact]
    public void TiesKeepBaselineAndDistanceBreaksTimeTieWithoutSymmetryAssumption()
    {
        var m = Matrix(4); var solver = new PrecedenceRouteSolver();
        Assert.Equal(new[] { 0, 1, 2, 3 }, solver.Solve(m, 2, TimeSpan.FromSeconds(2), default));
        m.Distances[1][3] = 1; m.Distances[3][2] = 1;
        Assert.Equal(new[] { 0, 1, 3, 2 }, solver.Solve(m, 2, TimeSpan.FromSeconds(2), default));
        m.Durations[1][3] = m.Distances[1][3] = null;
        Assert.Equal(new[] { 0, 1, 2, 3 }, solver.Solve(m, 2, TimeSpan.FromSeconds(2), default));
    }

    [Fact]
    public void HeuristicKeepsPrecedenceBaselineAndBoundedCancellation()
    {
        var m = Matrix(50); var random = new Random(9);
        for (var i = 0; i < 50; i++) for (var j = 0; j < 50; j++) { m.Durations[i][j] = random.Next(1, 100); m.Distances[i][j] = random.Next(1, 1000); }
        var clock = System.Diagnostics.Stopwatch.StartNew();
        var path = new PrecedenceRouteSolver().Solve(m, 20, TimeSpan.FromMilliseconds(20), default);
        Assert.True(clock.Elapsed < TimeSpan.FromSeconds(2)); Assert.Equal(0, path[0]); Assert.Equal(50, path.Distinct().Count());
        Assert.All(path.Take(20), i => Assert.True(i < 20)); Assert.All(path.Skip(20), i => Assert.True(i >= 20));
        Assert.True(Cost(m, path) <= Cost(m, Enumerable.Range(0, 50).ToArray()));
        Assert.Equal(Enumerable.Range(0, 50), new PrecedenceRouteSolver().Solve(m, 20, TimeSpan.Zero, default));
        using var cts = new CancellationTokenSource(); cts.Cancel();
        Assert.ThrowsAny<OperationCanceledException>(() => new PrecedenceRouteSolver().Solve(m, 20, TimeSpan.FromSeconds(1), cts.Token));
    }

    [Theory] [InlineData(false)] [InlineData(true)]
    public async Task RouteConfirmationDecidesImprovementAndDoesNotTrustMatrix(bool actuallyBetter)
    {
        var fake = new Providers(); var points = Stops(); var m = Matrix(4);
        m.Durations[1][3] = 1; m.Durations[3][2] = 1; fake.Matrix = m;
        fake.CandidateSeconds = actuallyBetter ? 90 : 110;
        var response = await Service(fake).SuggestAsync(new() { Stops = points.ToList() }, default);
        Assert.Equal(2, fake.RouteCalls); Assert.Equal(actuallyBetter, response.IsImproved);
        Assert.Equal(points.Select(p => p.Id), response.OriginalOrder);
        Assert.Equal(actuallyBetter ? new[] { points[0].Id, points[1].Id, points[3].Id, points[2].Id } : points.Select(p => p.Id), response.ProposedOrder);
        Assert.Equal(actuallyBetter ? -10 : 0, response.DurationDeltaSeconds);
        if (!actuallyBetter) Assert.Contains("Chưa tìm", response.Message);
        Assert.Equal(response.ProposedOrder, response.ProposedAreaChecks.Select(p => p.Id));
    }

    [Fact]
    public async Task DuplicateCoordinatesRemainSeparateVisitsWithIdChecks()
    {
        var fake = new Providers(); var points = Stops(); points[2] = points[2] with { Coordinate = points[0].Coordinate };
        var response = await Service(fake).SuggestAsync(new() { Stops = points.ToList() }, default);
        Assert.Equal(4, response.OriginalOrder.Count); Assert.Equal(4, response.OriginalAreaChecks.Count);
        Assert.NotEqual(response.OriginalAreaChecks[0].Id, response.OriginalAreaChecks[2].Id);
        Assert.Equal(response.OriginalAreaChecks[0].Check.Coordinate, response.OriginalAreaChecks[2].Check.Coordinate);
    }

    [Fact]
    public async Task ValidationRejectsBadGroupsIdsCoordinatesAndEffectiveProviderLimitBeforeCalls()
    {
        var fake = new Providers(); var valid = Stops();
        var invalid = new List<List<SuggestionStopDto>?> { null, new List<SuggestionStopDto>(), valid.Take(1).ToList(), valid.Reverse().ToList(),
            valid.Select(p => p with { Kind = "Pickup" }).ToList(), valid.Select(p => p with { Kind = "Delivery" }).ToList(),
            valid.Select(p => p with { Coordinate = valid[0].Coordinate }).ToList() };
        foreach (var wrong in new[] { valid[0] with { Id = Guid.Empty }, valid[0] with { Id = valid[1].Id }, valid[0] with { Kind = "Other" },
            valid[0] with { Coordinate = new() { Latitude = double.NaN, Longitude = 106 } }, valid[0] with { Coordinate = new() }, valid[0] with { Coordinate = null! }, null! })
        { var copy = valid.ToList(); copy[0] = wrong; invalid.Add(copy); }
        foreach (var list in invalid) await Assert.ThrowsAsync<BadRequestException>(() => Service(fake).SuggestAsync(new() { Stops = list }, default));
        await Assert.ThrowsAsync<BadRequestException>(() => Service(fake, new() { MaxStops = 50, TableMaxStops = 3 }).SuggestAsync(new() { Stops = valid.ToList() }, default));
        Assert.Equal(0, fake.RouteCalls);
    }

    [Fact]
    public async Task OverallDeadlineAndCallerCancellationAreDifferent()
    {
        var fake = new Providers { Block = true };
        var error = await Assert.ThrowsAsync<GeoProviderException>(() => Service(fake, new() { DeadlineSeconds = 1 }).SuggestAsync(new() { Stops = Stops().ToList() }, default));
        Assert.Equal(GeoFailure.Timeout, error.Failure);
        using var cts = new CancellationTokenSource(); cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Service(fake).SuggestAsync(new() { Stops = Stops().ToList() }, cts.Token));
    }

    [Fact]
    public async Task TableUsesLonLatBothAnnotationsAndPreservesNullEdges()
    {
        using var http = new HttpClient(new Handler((request, _) =>
        {
            Assert.Equal("/table/v1/driving/106.69,10.77;106.7,10.78", request.RequestUri!.AbsolutePath);
            Assert.Equal("?annotations=duration,distance", request.RequestUri.Query);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("{\"code\":\"Ok\",\"durations\":[[0,null],[3,0]],\"distances\":[[0,null],[7,0]]}") });
        })) { BaseAddress = new("https://unit.test/") };
        var matrix = await new OsrmRouteCostMatrixService(http).GetAsync([new(10.77, 106.69), new(10.78, 106.7)], default);
        Assert.Null(matrix.Durations[0][1]); Assert.Equal(3, matrix.Durations[1][0]); Assert.Equal(7, matrix.Distances[1][0]);
    }

    [Theory]
    [InlineData("{}")] [InlineData("not-json")]
    [InlineData("{\"code\":\"Ok\",\"durations\":[[0]],\"distances\":[[0]]}")]
    [InlineData("{\"code\":\"Ok\",\"durations\":[[0,-1],[3,0]],\"distances\":[[0,7],[7,0]]}")]
    [InlineData("{\"code\":\"Ok\",\"durations\":[[0,null],[3,0]],\"distances\":[[0,7],[7,0]]}")]
    public async Task InvalidTableRejected(string json)
    {
        using var http = new HttpClient(new Handler((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(json) }))) { BaseAddress = new("https://unit.test/") };
        var e = await Assert.ThrowsAsync<GeoProviderException>(() => new OsrmRouteCostMatrixService(http).GetAsync([new(10, 106), new(11, 107)], default));
        Assert.Equal(GeoFailure.InvalidResponse, e.Failure);
    }

    [Theory] [InlineData(200)] [InlineData(400)]
    public async Task NoTableMapsToNoRoute(int status)
    {
        using var http = new HttpClient(new Handler((_, _) => Task.FromResult(new HttpResponseMessage((HttpStatusCode)status) { Content = new StringContent("{\"code\":\"NoTable\"}") }))) { BaseAddress = new("https://unit.test/") };
        Assert.Equal(GeoFailure.NoRoute, (await Assert.ThrowsAsync<GeoProviderException>(() => new OsrmRouteCostMatrixService(http).GetAsync([new(10, 106), new(11, 107)], default))).Failure);
    }
    [Fact]
    public async Task TableTimeoutAndCancelPropagateSafely()
    {
        using var http = new HttpClient(new Handler((_, _) => throw new TaskCanceledException())) { BaseAddress = new("https://unit.test/") };
        var provider = new OsrmRouteCostMatrixService(http);
        Assert.Equal(GeoFailure.Timeout, (await Assert.ThrowsAsync<GeoProviderException>(() => provider.GetAsync([new(10, 106), new(11, 107)], default))).Failure);
        using var cts = new CancellationTokenSource(); cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => provider.GetAsync([new(10, 106), new(11, 107)], cts.Token));
    }
    private static RouteSuggestionService Service(Providers p, RouteSuggestionOptions? options = null) => new(p, p, p, new(), options ?? new());
    private sealed class Handler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> fn) : HttpMessageHandler
    { protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token) => fn(request, token); }
    private sealed class Providers : IRouteCostMatrixService, IRoutingService, IServiceAreaValidator
    {
        public RouteCostMatrix Matrix = RouteSuggestionTests.Matrix(4); public int RouteCalls; public double CandidateSeconds = 90; public bool Block;
        public Task<RouteCostMatrix> GetAsync(IReadOnlyList<GeoCoordinate> p, CancellationToken t) => Task.FromResult(Matrix);
        public async Task<RouteCalculationResult> CalculateAsync(IReadOnlyList<GeoCoordinate> p, CancellationToken t)
        { t.ThrowIfCancellationRequested(); RouteCalls++; if (Block) await Task.Delay(Timeout.Infinite, t); var seconds = RouteCalls == 1 ? 100 : CandidateSeconds;
          return new(1000, seconds, p) { Legs = TestRouteLegs.Result(1000, seconds, p.Count) }; }
        public ServiceAreaResult Validate(GeoCoordinate p) => new(p, p.Latitude < 10.772, null, "2020");
    }
}
