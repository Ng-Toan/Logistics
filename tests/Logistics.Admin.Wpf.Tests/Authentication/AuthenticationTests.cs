using Logistics.Admin.Wpf.Services.Maps;
using Logistics.Admin.Wpf.Services;
using Logistics.Admin.Wpf.Tests.Maps;
using Logistics.Contracts.Authentication;
using Microsoft.Extensions.Logging;
using System.Net.Http.Json;
using System.Net.Http;
using System.Net;

namespace Logistics.Admin.Wpf.Tests.Authentication;

public class AuthenticationRefreshTests
{
    [Theory][InlineData(false)][InlineData(true)]
    public async Task ReviewWriteNeverReplaysAfter401ButMayRefreshBeforeFirstSend(bool expired)
    {
        var session=Session(expired);var auth=new Auth();var calls=0;
        using var http=Http(new AuthenticationRefreshCoordinator(session,auth),(_,_)=>{calls++;return Task.FromResult(new HttpResponseMessage(HttpStatusCode.Unauthorized));});
        using var request=Request();request.Options.Set(AuthenticatedHttpHandler.NoReplay,true);
        using var response=await http.SendAsync(request);
        Assert.Equal(HttpStatusCode.Unauthorized,response.StatusCode);Assert.Equal(1,calls);Assert.Equal(expired?1:0,auth.Calls);
    }
    private static LoginResponse Login(string access = "fake-new", string refresh = "fake-refresh-new", bool expired = false) =>
        new(1, "test-admin", "Admin", access, DateTimeOffset.UtcNow.AddMinutes(expired ? -1 : 10), refresh, DateTimeOffset.UtcNow.AddDays(1), false);
    private static AuthenticationSession Session(bool expired = false) { var s = new AuthenticationSession(); s.Set(Login("fake-old", "fake-refresh-old", expired)); return s; }
    private static HttpClient Http(AuthenticationRefreshCoordinator coordinator, Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send) =>
        new(new AuthenticatedHttpHandler(coordinator) { InnerHandler = new Transport(send) }) { BaseAddress = new("https://api.test/") };
    private static HttpRequestMessage Request(string token = "fake-old") { var r = new HttpRequestMessage(HttpMethod.Post, "api/geo/routes"); r.Headers.Authorization = new("Bearer", token); r.Content = JsonContent.Create(new { value = 1 }); return r; }

    [Fact]
    public async Task ManualRouteAndSuggestionClientsUseOneSharedRefreshAndConfirmedResponses()
    {
        var session = Session(true); var pending = new TaskCompletionSource<LoginResponse>(TaskCreationOptions.RunContinuationsAsynchronously);
        var auth = new Auth { Refresh = (_, _) => pending.Task }; var coordinator = new AuthenticationRefreshCoordinator(session, auth);
        var stops = new Logistics.Contracts.Geospatial.SuggestionStopDto[]
        {
            new(Guid.NewGuid(), "Pickup", new() { Latitude = 10.77, Longitude = 106.69 }),
            new(Guid.NewGuid(), "Pickup", new() { Latitude = 10.78, Longitude = 106.70 }),
            new(Guid.NewGuid(), "Delivery", new() { Latitude = 10.79, Longitude = 106.71 })
        };
        var points = stops.Select(s => s.Coordinate).ToList();
        var checks = points.Select(p => new Logistics.Contracts.Geospatial.ServiceAreaResponse(p, true, null, "2020")).ToArray();
        var route = new Logistics.Contracts.Geospatial.RouteResponse(100, 10, new("LineString", points.Select(p => new[] { p.Longitude!.Value, p.Latitude!.Value }).ToArray()), checks)
        { Legs = TestRouteLegs.Dto(100, 10, points.Count) };
        var order = stops.Select(p => p.Id).ToArray(); var idChecks = stops.Select((p, i) => new Logistics.Contracts.Geospatial.StopAreaCheckDto(p.Id, checks[i])).ToArray();
        var suggestion = new Logistics.Contracts.Geospatial.RouteSuggestionResponse(order, order, route, route, idChecks, idChecks, 0, 0, false, "test", 50, "Chưa tìm được tuyến tốt hơn.");
        Task<HttpResponseMessage> Send(HttpRequestMessage r, CancellationToken ct)
        {
            Assert.Equal("fake-new", r.Headers.Authorization!.Parameter);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = r.RequestUri!.AbsolutePath.EndsWith("suggest") ? JsonContent.Create(suggestion) : JsonContent.Create(route) });
        }
        using var manualHttp = Http(coordinator, Send); using var suggestHttp = Http(coordinator, Send);
        var manual = new GeoApiClient(manualHttp, session).CalculateRouteAsync(new() { Coordinates = points }, default);
        var suggest = new GeoRouteSuggestionClient(suggestHttp, session).SuggestAsync(new() { Stops = stops.ToList() }, default);
        Assert.Equal(1, auth.Calls); pending.SetResult(Login());
        Assert.Equal(100, (await manual).DistanceMeters); Assert.False((await suggest).IsImproved); Assert.Equal(1, auth.Calls);
    }

    [Fact]
    public async Task ConcurrentRefreshNetworkFailureIsSharedAndNotRejectedSession()
    {
        var session = Session(true); var pending = new TaskCompletionSource<LoginResponse>(TaskCreationOptions.RunContinuationsAsynchronously);
        var auth = new Auth { Refresh = (_, _) => pending.Task }; var coordinator = new AuthenticationRefreshCoordinator(session, auth);
        var tasks = Enumerable.Range(0, 8).Select(_ => coordinator.GetTokenAsync("fake-old", false, default)).ToArray();
        pending.SetException(new AuthenticationApiException("network"));
        foreach (var task in tasks) { var e = await Assert.ThrowsAsync<AuthenticationRefreshException>(() => task); Assert.Equal(AuthenticationRefreshFailure.Connection, e.Failure); }
        Assert.Equal(1, auth.Calls); Assert.Equal("fake-old", session.AccessToken);
    }

    [Fact]
    public async Task ExpiredAccessRefreshesBeforeGeoSendAndUsesUpdatedSession()
    {
        var session = Session(true); var auth = new Auth(); var log = new CaptureLog();
        using var http = Http(new(session, auth, log), (r, _) =>
        {
            Assert.Equal("fake-new", r.Headers.Authorization!.Parameter);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = JsonContent.Create(new Logistics.Contracts.Geospatial.ServiceAreaResponse(MapTestViewModelTests.BenThanh.Coordinate, true, null, "2020")) });
        });
        var result = await new GeoApiClient(http, session).ValidateServiceAreaAsync(MapTestViewModelTests.BenThanh.Coordinate, default);
        Assert.True(result.IsInServiceArea); Assert.Equal(1, auth.Calls); Assert.Equal("fake-new", session.AccessToken); Assert.Equal("fake-refresh-new", session.RefreshToken);
        Assert.Contains(log.Messages, m => m.Contains("succeeded")); Assert.DoesNotContain("fake-", string.Join(" ", log.Messages));
    }

    [Theory] [InlineData(false)] [InlineData(true)]
    public async Task UnauthorizedRefreshesAndReplaysBodyOnceEvenIfReplayStill401(bool stillUnauthorized)
    {
        var session = Session(); var auth = new Auth(); var calls = 0;
        using var http = Http(new(session, auth), async (r, ct) =>
        {
            calls++; Assert.Equal(calls == 1 ? "fake-old" : "fake-new", r.Headers.Authorization!.Parameter);
            Assert.Equal(1, (await r.Content!.ReadFromJsonAsync<Dictionary<string, int>>(cancellationToken: ct))!["value"]);
            return new(calls == 1 || stillUnauthorized ? HttpStatusCode.Unauthorized : HttpStatusCode.OK);
        });
        using var request = Request(); using var result = await http.SendAsync(request);
        Assert.Equal(stillUnauthorized ? HttpStatusCode.Unauthorized : HttpStatusCode.OK, result.StatusCode); Assert.Equal(2, calls); Assert.Equal(1, auth.Calls);
    }

    [Fact]
    public async Task ProactiveRefreshFollowedBy401DoesNotRefreshAgain()
    {
        var session = Session(true); var auth = new Auth(); var calls = 0;
        using var http = Http(new(session, auth), (_, _) => { calls++; return Task.FromResult(new HttpResponseMessage(HttpStatusCode.Unauthorized)); });
        using var r = Request(); using var response = await http.SendAsync(r);
        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode); Assert.Equal(1, auth.Calls); Assert.Equal(1, calls);
    }

    [Fact]
    public async Task ParallelClientsAndLateOld401ShareOneRotatingRefresh()
    {
        var session = Session(); var pending = new TaskCompletionSource<LoginResponse>(TaskCreationOptions.RunContinuationsAsynchronously);
        var auth = new Auth { Refresh = (_, _) => pending.Task }; var coordinator = new AuthenticationRefreshCoordinator(session, auth);
        var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously); int oldCalls = 0;
        async Task<HttpResponseMessage> Send(HttpRequestMessage r, CancellationToken ct)
        {
            if (r.Headers.Authorization!.Parameter == "fake-new") return new(HttpStatusCode.OK);
            if (Interlocked.Increment(ref oldCalls) == 8) ready.SetResult();
            await ready.Task.WaitAsync(ct); return new(HttpStatusCode.Unauthorized);
        }
        using var first = Http(coordinator, Send); using var second = Http(coordinator, Send);
        var tasks = Enumerable.Range(0, 8).Select(i => (i % 2 == 0 ? first : second).SendAsync(Request())).ToArray();
        await ready.Task.WaitAsync(TimeSpan.FromSeconds(2));
        while (auth.Calls == 0) await Task.Yield();
        pending.SetResult(Login());
        var responses = await Task.WhenAll(tasks); foreach (var r in responses) { Assert.Equal(HttpStatusCode.OK, r.StatusCode); r.Dispose(); }
        Assert.Equal(1, auth.Calls); Assert.Equal(8, oldCalls);
    }

    [Fact]
    public async Task RejectedRefreshReturns401WithoutReplayingOrStormingSameSession()
    {
        var session = Session(); var auth = new Auth { Refresh = (_, _) => throw new AuthenticationApiException("test rejected", HttpStatusCode.Unauthorized) }; var calls = 0;
        using var http = Http(new(session, auth), (_, _) => { calls++; return Task.FromResult(new HttpResponseMessage(HttpStatusCode.Unauthorized)); });
        for (var i = 0; i < 2; i++) { using var r = Request(); using var result = await http.SendAsync(r); Assert.Equal(HttpStatusCode.Unauthorized, result.StatusCode); }
        Assert.Equal(1, auth.Calls); Assert.Equal(2, calls);
    }

    [Theory] [InlineData(403)] [InlineData(502)] [InlineData(504)]
    public async Task ForbiddenAndProviderFailuresNeverRefresh(int status)
    {
        var auth = new Auth(); using var http = Http(new(Session(), auth), (_, _) => Task.FromResult(new HttpResponseMessage((HttpStatusCode)status)));
        using var r = Request(); using var result = await http.SendAsync(r); Assert.Equal(status, (int)result.StatusCode); Assert.Equal(0, auth.Calls);
    }

    [Theory] [InlineData(false)] [InlineData(true)]
    public async Task RefreshNetworkOrTimeoutIsNotSessionExpiryAndCanBeRetried(bool timeout)
    {
        var session = Session(true); var auth = new Auth { Refresh = (_, _) => throw new AuthenticationApiException("network", isTimeout: timeout) };
        using var http = Http(new(session, auth), (_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = JsonContent.Create(new Logistics.Contracts.Geospatial.ServiceAreaResponse(MapTestViewModelTests.BenThanh.Coordinate, true, null, "2020")) }));
        var client = new GeoApiClient(http, session);
        var error = await Assert.ThrowsAsync<GeoApiException>(() => client.ValidateServiceAreaAsync(MapTestViewModelTests.BenThanh.Coordinate, default));
        Assert.Equal(timeout ? GeoApiFailure.Timeout : GeoApiFailure.Connection, error.Failure); Assert.Equal("fake-old", session.AccessToken);
        auth.Refresh = (_, _) => Task.FromResult(Login()); await client.ValidateServiceAreaAsync(MapTestViewModelTests.BenThanh.Coordinate, default); Assert.Equal(2, auth.Calls);
    }

    [Fact]
    public async Task CancellingOneWaiterDoesNotCancelSharedRefreshOrOverwriteNewLogin()
    {
        var session = Session(true); var pending = new TaskCompletionSource<LoginResponse>(TaskCreationOptions.RunContinuationsAsynchronously); var auth = new Auth { Refresh = (_, _) => pending.Task };
        var coordinator = new AuthenticationRefreshCoordinator(session, auth); using var cancel = new CancellationTokenSource();
        var first = coordinator.GetTokenAsync("fake-old", false, cancel.Token); var second = coordinator.GetTokenAsync("fake-old", false, default);
        cancel.Cancel(); await Assert.ThrowsAnyAsync<OperationCanceledException>(() => first);
        session.Set(Login("fake-other-login", "fake-other-refresh")); pending.SetResult(Login());
        Assert.Equal("fake-other-login", await second); Assert.Equal("fake-other-refresh", session.RefreshToken); Assert.Equal(1, auth.Calls);
    }

    [Fact]
    public async Task AnonymousLoginAndRefreshRequestsBypassHandler()
    {
        var auth = new Auth(); var calls = 0; using var http = Http(new(Session(true), auth), (_, _) => { calls++; return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)); });
        using var result = await http.PostAsync("api/auth/refresh", JsonContent.Create(new { refreshToken = "fake-only" })); Assert.Equal(1, calls); Assert.Equal(0, auth.Calls);
    }

    [Fact]
    public async Task LogoutUsesRotatedRefreshTokenAndOtherAuthApiUsesSharedHandler()
    {
        var session = Session(true); var auth = new Auth();
        using var http = Http(new(session, auth), async (r, ct) =>
        {
            Assert.Equal("fake-new", r.Headers.Authorization!.Parameter);
            var body = await r.Content!.ReadFromJsonAsync<RefreshTokenRequest>(cancellationToken: ct);
            Assert.Equal("fake-refresh-new", body!.RefreshToken); return new(HttpStatusCode.NoContent);
        });
        await new AuthenticationApiClient(http, session).LogoutAsync("fake-refresh-old"); Assert.Equal(1, auth.Calls);
    }

    [Fact]
    public async Task ExistingRefreshClientUsesAnonymousEndpoint()
    {
        var session = Session(true); int calls = 0;
        using var raw = new HttpClient(new Transport(async (r, ct) =>
        {
            calls++; Assert.Equal("/api/auth/refresh", r.RequestUri!.AbsolutePath); Assert.Null(r.Headers.Authorization);
            Assert.Equal("fake-refresh-old", (await r.Content!.ReadFromJsonAsync<RefreshTokenRequest>(cancellationToken: ct))!.RefreshToken);
            return new(HttpStatusCode.OK) { Content = JsonContent.Create(Login()) };
        })) { BaseAddress = new("https://api.test/") };
        var coordinator = new AuthenticationRefreshCoordinator(session, new AuthenticationApiClient(raw, session));
        Assert.Equal("fake-new", await coordinator.GetTokenAsync("fake-old", false, default)); Assert.Equal(1, calls);
    }

    private sealed class Transport(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send) : HttpMessageHandler
    { protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) => send(request, cancellationToken); }
    private sealed class Auth : IAuthenticationApiClient
    {
        public int Calls; public Func<string, CancellationToken, Task<LoginResponse>> Refresh = (_, _) => Task.FromResult(Login());
        public Task<LoginResponse> RefreshAsync(string refreshToken, string? deviceName = null, CancellationToken cancellationToken = default) { Interlocked.Increment(ref Calls); return Refresh(refreshToken, cancellationToken); }
        public Task<LoginResponse> LoginAdminAsync(LoginRequest request, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<LoginResponse> ChangeTemporaryPasswordAsync(ChangePasswordRequest request, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task ChangePasswordAsync(ChangePasswordRequest request, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task LogoutAsync(string refreshToken, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<CurrentUserResponse> GetCurrentUserAsync(CancellationToken cancellationToken = default) => throw new NotSupportedException();
    }
    private sealed class CaptureLog : ILogger<AuthenticationRefreshCoordinator>
    {
        public List<string> Messages = []; public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) => Messages.Add(formatter(state, exception));
    }
}

public sealed class HttpsClientTransportTests
{
    private sealed class Backend : HttpMessageHandler
    {
        public List<Uri> Requests { get; } = [];
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Requests.Add(request.RequestUri!);
            Assert.Equal("https", request.RequestUri!.Scheme);
            if (request.RequestUri.AbsolutePath == "/api/auth/admin/login")
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = JsonContent.Create(new LoginResponse(
                    1, "synthetic-admin", "Admin", "synthetic-access", DateTimeOffset.UtcNow.AddMinutes(10), "synthetic-refresh", DateTimeOffset.UtcNow.AddDays(1), false)) });
            Assert.Equal("/api/auth/me", request.RequestUri.AbsolutePath);
            Assert.Equal("synthetic-access", request.Headers.Authorization!.Parameter);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = JsonContent.Create(new CurrentUserResponse(1, "synthetic-admin", "Admin", false)) });
        }
    }
    [Fact]
    public async Task Wpf_login_and_auth_me_use_the_same_direct_https_endpoint_with_bearer()
    {
        var backend = new Backend();
        using var http = new HttpClient(backend) { BaseAddress = new Uri("https://localhost:7202/") };
        var session = new AuthenticationSession(); var client = new AuthenticationApiClient(http, session);
        session.Set(await client.LoginAdminAsync(new() { Username = "synthetic-admin", Password = "synthetic-password" }));
        Assert.Equal("Admin", (await client.GetCurrentUserAsync()).Role);
        Assert.Equal(2, backend.Requests.Count);
        Assert.All(backend.Requests, uri => Assert.Equal(7202, uri.Port));
    }
}
