using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Logistics.Admin.Wpf.Services;
using Logistics.Admin.Wpf.Services.Maps;
using Logistics.Contracts.Authentication;
using Logistics.Contracts.Geospatial;

namespace Logistics.UnitTests.Geospatial;

public partial class GeoWpfApiClientTests
{
    [Fact]
    public async Task SendsExistingContractsWithRequestScopedSessionTokenAndCancellation()
    {
        var session = new TestSession();
        using var cancellation = new CancellationTokenSource();
        var handler = new FakeHandler(async (request, token) =>
        {
            Assert.Equal(HttpMethod.Post, request.Method);
            Assert.Equal("/api/geo/geocode", request.RequestUri!.AbsolutePath);
            Assert.Equal("Bearer", request.Headers.Authorization!.Scheme);
            Assert.Equal("unit-test-access", request.Headers.Authorization.Parameter);
            Assert.True(token.CanBeCanceled);
            var body = await request.Content!.ReadFromJsonAsync<GeocodeRequest>(cancellationToken: token);
            Assert.Equal("Chợ Bến Thành", body!.Address);
            return new(HttpStatusCode.OK) { Content = JsonContent.Create(new GeocodeResponse([MapTestViewModelTests.BenThanh])) };
        });
        using var http = new HttpClient(handler) { BaseAddress = new("https://api.test/") };
        var client = new GeoApiClient(http, session);
        var response = await client.GeocodeAsync(new() { Address = "Chợ Bến Thành" }, cancellation.Token);
        Assert.Single(response.Candidates);
        Assert.Null(http.DefaultRequestHeaders.Authorization);
    }

    [Theory]
    [InlineData(400, "", GeoApiFailure.InvalidInput)]
    [InlineData(401, "", GeoApiFailure.SessionExpired)]
    [InlineData(403, "", GeoApiFailure.Forbidden)]
    [InlineData(503, "ServiceAreaUnavailable", GeoApiFailure.ServiceAreaUnavailable)]
    [InlineData(504, "Timeout", GeoApiFailure.Timeout)]
    [InlineData(502, "Connection", GeoApiFailure.Connection)]
    [InlineData(502, "InvalidResponse", GeoApiFailure.InvalidResponse)]
    [InlineData(502, "Http", GeoApiFailure.Provider)]
    [InlineData(500, "", GeoApiFailure.Server)]
    [InlineData(422, "NoRoute", GeoApiFailure.NoRoute)]
    public async Task MapsProblemDetailsToSafeMessages(int status, string code, GeoApiFailure expected)
    {
        using var http = Http((_, _) => Task.FromResult(new HttpResponseMessage((HttpStatusCode)status)
        { Content = JsonContent.Create(new { detail = "Do not show stacktrace https://example.test/?key=unit-fake-secret", code }) }));
        var client = new GeoApiClient(http, new TestSession());
        var exception = await Assert.ThrowsAsync<GeoApiException>(() => client.ValidateServiceAreaAsync(MapTestViewModelTests.BenThanh.Coordinate, default));
        Assert.Equal(expected, exception.Failure);
        Assert.Equal((HttpStatusCode)status, exception.StatusCode);
        Assert.DoesNotContain("unit-fake-secret", exception.ToString());
        Assert.DoesNotContain("https://", exception.Message);
    }

    [Theory]
    [InlineData("not-json")]
    [InlineData("null")]
    [InlineData("{}")]
    [InlineData("{\"candidates\":[{\"displayName\":\"test\",\"coordinate\":{\"latitude\":91,\"longitude\":106}}]}")]
    public async Task RejectsMalformedOrUnusableGeocodingResponse(string body)
    {
        using var http = Http((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
        { Content = new StringContent(body, Encoding.UTF8, "application/json") }));
        var exception = await Assert.ThrowsAsync<GeoApiException>(() => new GeoApiClient(http, new TestSession()).GeocodeAsync(new() { Address = "test" }, default));
        Assert.Equal(GeoApiFailure.InvalidResponse, exception.Failure);
    }

    [Fact]
    public async Task DistinguishesConnectionTimeoutAndCallerCancellation()
    {
        using var connectionHttp = Http((_, _) => throw new HttpRequestException("raw-secret-url"));
        Assert.Equal(GeoApiFailure.Connection, (await Assert.ThrowsAsync<GeoApiException>(() => new GeoApiClient(connectionHttp, new TestSession()).GeocodeAsync(new(), default))).Failure);
        using var timeoutHttp = Http((_, _) => throw new TaskCanceledException());
        Assert.Equal(GeoApiFailure.Timeout, (await Assert.ThrowsAsync<GeoApiException>(() => new GeoApiClient(timeoutHttp, new TestSession()).GeocodeAsync(new(), default))).Failure);
        using var cancellation = new CancellationTokenSource();
        using var cancelledHttp = Http((_, _) => { cancellation.Cancel(); throw new OperationCanceledException(cancellation.Token); });
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => new GeoApiClient(cancelledHttp, new TestSession()).GeocodeAsync(new(), cancellation.Token));
    }

    [Fact]
    public async Task MissingSessionDoesNotSendRequests()
    {
        var session = new TestSession();
        session.Clear();
        var calls = 0;
        using var http = Http((_, _) => { calls++; throw new Exception(); });
        var exception = await Assert.ThrowsAsync<GeoApiException>(() => new GeoApiClient(http, session).GeocodeAsync(new(), default));
        Assert.Equal(GeoApiFailure.SessionExpired, exception.Failure);
        Assert.Equal(0, calls);
    }

    [Fact]
    public async Task SharedProblemDetailsReaderPreservesDetailErrorsAndCode()
    {
        using var detail = new HttpResponseMessage(HttpStatusCode.BadRequest) { Content = JsonContent.Create(new { detail = "detail", code = "Connection", errors = new { Address = new[] { "error" } } }) };
        var problem = await ApiProblemDetails.ReadAsync(detail, default);
        Assert.Equal("detail", problem.Detail);
        Assert.Equal("error", problem.FirstValidationError);
        Assert.Equal("Connection", problem.Code);
        using var invalid = new HttpResponseMessage(HttpStatusCode.BadRequest) { Content = new StringContent("not-json") };
        Assert.Null((await ApiProblemDetails.ReadAsync(invalid, default)).Detail);
    }

    [Fact]
    public async Task ValidateUsesNamedCoordinatesAndRejectsResponseForDifferentPoint()
    {
        using var http = Http(async (request, token) =>
        {
            Assert.Equal("/api/geo/service-area/validate", request.RequestUri!.AbsolutePath);
            var point = await request.Content!.ReadFromJsonAsync<CoordinateDto>(cancellationToken: token);
            Assert.Equal(10.9071092, point!.Latitude);
            Assert.Equal(106.7700918, point.Longitude);
            return new(HttpStatusCode.OK)
            { Content = JsonContent.Create(new ServiceAreaResponse(MapTestViewModelTests.BenThanh.Coordinate, true, null, "test-version")) };
        });
        var exception = await Assert.ThrowsAsync<GeoApiException>(() => new GeoApiClient(http, new TestSession()).ValidateServiceAreaAsync(MapTestViewModelTests.DiAn.Coordinate, default));
        Assert.Equal(GeoApiFailure.InvalidResponse, exception.Failure);
    }

    private static HttpClient Http(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send) => new(new FakeHandler(send)) { BaseAddress = new("https://api.test/") };
    [Fact]
    public async Task SuggestionClientPostsVisitIdsWithSessionAndReturnsValidatedConfirmedPlans()
    {
        var points = RouteSuggestionTests.Stops().ToList(); var calls = 0;
        using var http = Http(async (request, token) =>
        {
            calls++; Assert.Equal(HttpMethod.Post, request.Method); Assert.Equal("/api/geo/routes/suggest", request.RequestUri!.AbsolutePath);
            Assert.Equal("unit-test-access", request.Headers.Authorization!.Parameter); Assert.True(token.CanBeCanceled);
            var body = await request.Content!.ReadFromJsonAsync<RouteSuggestionRequest>(cancellationToken: token);
            Assert.Equal(points.Select(p => p.Id), body!.Stops!.Select(p => p.Id));
            Assert.Equal(points.Select(p => p.Kind), body.Stops!.Select(p => p.Kind));
            return new(HttpStatusCode.OK) { Content = JsonContent.Create(MapSuggestionTests.Response(body)) };
        });
        var result = await new GeoRouteSuggestionClient(http, new TestSession()).SuggestAsync(new() { Stops = points }, default);
        Assert.True(result.IsImproved); Assert.Equal(1, calls); Assert.Null(http.DefaultRequestHeaders.Authorization);
    }
    [Fact]
    public async Task MultiPointRequestRetainsEveryOccurrenceAndUsesOneAuthenticatedPost()
    {
        var a = MapTestViewModelTests.BenThanh.Coordinate; var b = MapTestViewModelTests.DiAn.Coordinate;
        var points = new List<CoordinateDto> { a, b, a, b }; var calls = 0;
        using var http = Http(async (request, token) =>
        {
            calls++; Assert.Equal(HttpMethod.Post, request.Method); Assert.Equal("/api/geo/routes", request.RequestUri!.AbsolutePath);
            Assert.Equal("unit-test-access", request.Headers.Authorization!.Parameter);
            var body = await request.Content!.ReadFromJsonAsync<RouteRequest>(cancellationToken: token);
            Assert.Equal(points.Select(p => p.Latitude), body!.Coordinates!.Select(p => p.Latitude));
            Assert.Equal(points.Select(p => p.Longitude), body.Coordinates!.Select(p => p.Longitude));
            return new(HttpStatusCode.OK) { Content = JsonContent.Create(MapRoutingTests.Route with
            { ServiceAreaChecks = points.Select(p => new ServiceAreaResponse(p, false, "outside", "2020")).ToArray(),
              Legs = TestRouteLegs.Dto(MapRoutingTests.Route.DistanceMeters, MapRoutingTests.Route.DurationSeconds, points.Count) }) };
        });
        var result = await new GeoApiClient(http, new TestSession()).CalculateRouteAsync(new() { Coordinates = points }, default);
        Assert.Equal(1, calls); Assert.Equal(4, result.ServiceAreaChecks.Count);
    }

    [Fact]
    public async Task ClientRejectsOverLimitBeforeHttpWithoutTruncation()
    {
        var calls = 0; using var http = Http((_, _) => { calls++; throw new Exception(); });
        var client = new GeoApiClient(http, new TestSession());
        var error = await Assert.ThrowsAsync<GeoApiException>(() => client.CalculateRouteAsync(new()
        { Coordinates = Enumerable.Repeat(MapTestViewModelTests.BenThanh.Coordinate, GeoApiClient.MaxRoutePoints + 1).ToList() }, default));
        Assert.Equal(GeoApiFailure.InvalidInput, error.Failure); Assert.Equal(0, calls);
    }
    [Fact]
    public async Task RoutingPostsContractsWithOrderedCoordinatesAndSession()
    {
        using var http = Http(async (request,token) =>
        {
            Assert.Equal("/api/geo/routes", request.RequestUri!.AbsolutePath);
            Assert.Equal("unit-test-access", request.Headers.Authorization!.Parameter);
            var body = await request.Content!.ReadFromJsonAsync<RouteRequest>(cancellationToken: token);
            Assert.Equal(10.7725301,body!.Coordinates![0].Latitude);
            Assert.Equal(106.7700918,body.Coordinates[1].Longitude);
            return new(HttpStatusCode.OK) { Content = JsonContent.Create(MapRoutingTests.Route) };
        });
        var result = await new GeoApiClient(http,new TestSession()).CalculateRouteAsync(new() { Coordinates = [MapTestViewModelTests.BenThanh.Coordinate,MapTestViewModelTests.DiAn.Coordinate] },default);
        Assert.Equal(MapRoutingTests.Route.DistanceMeters,result.DistanceMeters);
    }
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task TimeoutKeepsElapsedTimeAndDistinguishesHttpResponse(bool apiReplied)
    {
        using var http = Http((_, _) => apiReplied
            ? Task.FromResult(new HttpResponseMessage(HttpStatusCode.GatewayTimeout) { Content = new StringContent("{}") })
            : Task.FromException<HttpResponseMessage>(new TaskCanceledException()));
        var error = await Assert.ThrowsAsync<GeoApiException>(() => new GeoApiClient(http, new TestSession()).GeocodeAsync(new() { Address = "Public place" }, default));
        Assert.Equal(GeoApiFailure.Timeout, error.Failure);
        Assert.NotNull(error.ElapsedMilliseconds); Assert.True(error.ElapsedMilliseconds >= 0);
        Assert.Equal(apiReplied ? HttpStatusCode.GatewayTimeout : (HttpStatusCode?)null, error.StatusCode);
        Assert.DoesNotContain("unit-test-access", error.Message);
    }
    private sealed class FakeHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send) : HttpMessageHandler
    { protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) => send(request, cancellationToken); }

    private sealed class TestSession : IAuthenticationSession
    {
        public long? AccountId => 1;
        public string? Username => "unit-test-admin";
        public string? Role => "Admin";
        public string? AccessToken { get; private set; } = "unit-test-access";
        public DateTimeOffset? AccessTokenExpiresAt { get; private set; } = DateTimeOffset.UtcNow.AddHours(1);
        public string? RefreshToken => null;
        public DateTimeOffset? RefreshTokenExpiresAt => null;
        public bool IsAuthenticated => AccessToken is not null;
        public void Clear() => AccessToken = null;
        public void Expire() => AccessTokenExpiresAt = DateTimeOffset.UtcNow.AddHours(-1);
        public void Set(LoginResponse response) => throw new NotSupportedException();
        public void Update(CurrentUserResponse user) => throw new NotSupportedException();
    }
}
