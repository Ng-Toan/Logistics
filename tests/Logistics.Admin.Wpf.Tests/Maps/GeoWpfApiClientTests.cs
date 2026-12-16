using Logistics.Admin.Wpf.Services.Maps;
using Logistics.Admin.Wpf.Services;
using Logistics.Admin.Wpf.ViewModels;
using Logistics.Contracts.Authentication;
using Logistics.Contracts.Geospatial;
using System.Diagnostics;
using System.Net.Http.Json;
using System.Net.Http;
using System.Net;
using System.Text.Json;
using System.Text;

namespace Logistics.Admin.Wpf.Tests.Maps;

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
        var points = new List<SuggestionStopDto>
        {
            new(Guid.NewGuid(), "Pickup", new() { Latitude = 10.77, Longitude = 106.69 }),
            new(Guid.NewGuid(), "Pickup", new() { Latitude = 10.78, Longitude = 106.70 }),
            new(Guid.NewGuid(), "Delivery", new() { Latitude = 10.79, Longitude = 106.71 }),
            new(Guid.NewGuid(), "Delivery", new() { Latitude = 10.80, Longitude = 106.72 })
        };
        var calls = 0;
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
    [Fact]public async Task ReversePostsCanonicalCoordinateThroughBackendAndValidatesSuggestion()
    {
        using var http=Http(async(r,t)=>
        {
            Assert.Equal("/api/geo/reverse",r.RequestUri!.AbsolutePath);Assert.Equal("unit-test-access",r.Headers.Authorization!.Parameter);
            var point=await r.Content!.ReadFromJsonAsync<CoordinateDto>(cancellationToken:t);
            Assert.Equal(10.765433,point!.Latitude);Assert.Equal(106.123457,point.Longitude);
            return new(HttpStatusCode.OK){Content=JsonContent.Create(new GeocodeResponse([new("Gợi ý",new(){Latitude=10.8,Longitude=106.2},null,null)]))};
        });
        var result=await new GeoApiClient(http,new TestSession()).ReverseAsync(new(){Latitude=10.765433,Longitude=106.123457},default);
        Assert.Single(result.Candidates);
    }
    [Theory][InlineData("{}")][InlineData("{\"candidates\":[null]}")][InlineData("{\"candidates\":[{\"displayName\":\"test\",\"coordinate\":{\"latitude\":91,\"longitude\":106}}]}")]
    public async Task ReverseRejectsMalformedResponse(string body)
    {
        using var http=Http((_,_)=>Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK){Content=new StringContent(body,Encoding.UTF8,"application/json")}));
        Assert.Equal(GeoApiFailure.InvalidResponse,(await Assert.ThrowsAsync<GeoApiException>(()=>new GeoApiClient(http,new TestSession()).ReverseAsync(new(){Latitude=10,Longitude=106},default))).Failure);
    }
    [Fact]public async Task ReverseValidatesBeforeHttpAndRequiresSession()
    {
        using var http=Http((_,_)=>throw new Exception("Must not send"));var session=new TestSession();var client=new GeoApiClient(http,session);
        Assert.Equal(GeoApiFailure.InvalidInput,(await Assert.ThrowsAsync<GeoApiException>(()=>client.ReverseAsync(new(){Latitude=91,Longitude=106},default))).Failure);
        session.Clear();Assert.Equal(GeoApiFailure.SessionExpired,(await Assert.ThrowsAsync<GeoApiException>(()=>client.ReverseAsync(new(){Latitude=10,Longitude=106},default))).Failure);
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

public class GeocodingLatencyTests
{
    [Theory]
    [InlineData("geocoding-cache;desc=\"miss\", photon;dur=123.456", "miss", 123.456)]
    [InlineData("geocoding-cache;desc=\"hit\"", "hit", null)]
    [InlineData("geocoding-cache;desc=\"coalesced\", photon;dur=100", "coalesced", 100.0)]
    [InlineData("photon;dur=NaN, geocoding-cache;desc=\"untrusted\"", "unknown", null)]
    [InlineData("photon;dur=-5", "unknown", null)]
    public void TimingHeadersAreParsedWithoutEchoingArbitraryData(string header,string cache,double? photon)
    {
        var result=GeoSearchTiming.FromHeader(10,Stopwatch.GetTimestamp(),header);
        Assert.Equal(cache,result.CacheStatus); Assert.Equal(photon,result.PhotonMilliseconds);
    }

    [Fact]
    public async Task ClientMeasuresSingleRequestAndIncludesBodyReceiveButNoAutomaticRetry()
    {
        using var handler=new Handler(); using var http=new HttpClient(handler){BaseAddress=new("https://api.test/")};
        var client=new GeoApiClient(http,new Session());
        var result=await client.GeocodeMeasuredAsync(new(){Address="test"},default);
        Assert.Equal(1,handler.Calls); Assert.True(result.Timing.HttpMilliseconds>=20);
        Assert.Equal("miss",result.Timing.CacheStatus); Assert.Equal(123.456,result.Timing.PhotonMilliseconds);
        Assert.True(Stopwatch.GetElapsedTime(result.Timing.ResponseTimestamp).TotalMilliseconds>=0);
        handler.Fail=true;
        await Assert.ThrowsAsync<GeoApiException>(()=>client.GeocodeMeasuredAsync(new(){Address="test"},default));
        Assert.Equal(2,handler.Calls);
    }

    [Fact]
    public async Task ResultsPublishWithoutWaitingForAnyAreaCheckAndBusyUiCanContinueWhileAwaiting()
    {
        var api=new Fake(); using var model=new MapTestViewModel(api){Address="test"};
        var running=model.SearchAsync(); Assert.True(model.IsSearching); Assert.False(running.IsCompleted);
        model.Address="input still editable"; await model.SearchAsync(); Assert.Equal(1,api.Calls);
        api.Completion.SetResult(new(new([MapTestViewModelTests.BenThanh]),new(100,Stopwatch.GetTimestamp(),90,"miss")));
        await running; Assert.Single(model.Candidates); Assert.Equal(0,api.AreaCalls);
        Assert.Null(model.SelectedResult); Assert.Contains("chờ frame",model.SearchTimingText);
        model.MarkSearchRendered(model.SearchRenderVersion); Assert.DoesNotContain("chờ frame",model.SearchTimingText);
        model.SelectedResult=model.Candidates[0]; Assert.Equal(1,api.AreaCalls); Assert.True(model.IsValidating);
    }

    [Fact]
    public async Task LateMeasuredResponseCannotReplaceMapPreviewOrCurrentTiming()
    {
        var api=new Fake(); using var model=new MapTestViewModel(api){Address="test"};
        var running=model.SearchAsync(); model.MapPickEnabled=true; model.SelectMapPoint(MapTestViewModelTests.DiAn.Coordinate);
        api.Completion.SetResult(new(new([MapTestViewModelTests.BenThanh]),new(100,Stopwatch.GetTimestamp(),90,"miss")));
        await running; Assert.Empty(model.Candidates); Assert.Equal("Chọn trên bản đồ",model.PreviewSource);
        Assert.Equal("Chưa có số đo tìm kiếm.",model.SearchTimingText);
    }
    private sealed class Fake : IGeoApiClient, IMeasuredGeocodingClient
    {
        public int Calls,AreaCalls;
        public TaskCompletionSource<MeasuredGeocodeResponse> Completion=new();
        public Task<MeasuredGeocodeResponse> GeocodeMeasuredAsync(GeocodeRequest r,CancellationToken t){Calls++;return Completion.Task;}
        public Task<GeocodeResponse> GeocodeAsync(GeocodeRequest r,CancellationToken t)=>throw new NotSupportedException();
        public Task<ServiceAreaResponse> ValidateServiceAreaAsync(CoordinateDto c,CancellationToken t){AreaCalls++;return new TaskCompletionSource<ServiceAreaResponse>().Task;}
        public Task<RouteResponse> CalculateRouteAsync(RouteRequest r,CancellationToken t)=>throw new NotSupportedException();
    }
    private sealed class Handler : HttpMessageHandler
    {
        public int Calls; public bool Fail;
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,CancellationToken token)
        {
            Calls++; await Task.Delay(25,token);
            var response=new HttpResponseMessage(Fail?HttpStatusCode.BadGateway:HttpStatusCode.OK){Content=JsonContent.Create(new GeocodeResponse([MapTestViewModelTests.BenThanh]))};
            response.Headers.TryAddWithoutValidation("Server-Timing","geocoding-cache;desc=\"miss\", photon;dur=123.456"); return response;
        }
    }
    private sealed class Session : IAuthenticationSession
    {
        public long? AccountId=>1;
        public string? Username=>"test";
        public string? Role=>"Admin";
        public string? AccessToken=>"test-token";
        public DateTimeOffset? AccessTokenExpiresAt=>DateTimeOffset.UtcNow.AddMinutes(5);
        public string? RefreshToken=>null;
        public DateTimeOffset? RefreshTokenExpiresAt=>null;
        public bool IsAuthenticated=>true;
        public void Set(LoginResponse response)=>throw new NotSupportedException();
        public void Update(CurrentUserResponse response)=>throw new NotSupportedException();
        public void Clear(){}
    }
}
